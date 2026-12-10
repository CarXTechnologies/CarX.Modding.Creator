using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CarX.Modding.Creator.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CarX.Modding.Creator.Editor
{
	/// <summary>
	/// Builds scene statics into sectors before export. Render: one mesh per cell (and compatible renderer settings) with a submesh per
	/// material; sector meshes are grouped with a shared material library (one geometry file and one .mtl per group). Colliders use their
	/// own, larger sector. Small pieces move to a neighbouring sector.
	/// </summary>
	public sealed class SceneExportOptimization : IDisposable
	{
		// Task.Delay(1) costs ~15 ms on Windows: yield to the editor once per interval, not per object.
		private const long YieldIntervalMilliseconds = 50;
		// Base sector triangles per material group: the group's text OBJ with LODs stays within the runtime file size limit.
		private const int GroupTriangleBudget = 1000000;
		// Cell block when ordering sectors into groups: neighbouring sectors land in one group and share materials.
		private const int GroupBlockShift = 2;

		private sealed class Chunk
		{
			public Material material;
			public EntityId materialId;
			public readonly SectorMeshGeometry.Builder geometry = new();
		}

		private sealed class Bucket
		{
			public string group;
			public Vector3Int cell;
			public bool collider;
			public MeshRenderer renderer;
			public IMarkerDataSource surface;
			public readonly List<Chunk> chunks = new();
			private readonly Dictionary<EntityId, Chunk> m_open = new();

			public int TriangleCount => chunks.Sum(c => c.geometry.TriangleCount);

			public int MaterialTriangles(EntityId materialId)
			{
				return chunks.Where(c => c.materialId == materialId).Sum(c => c.geometry.TriangleCount);
			}

			public void Add(Material material, EntityId materialId, SectorMeshGeometry.Vertex a, SectorMeshGeometry.Vertex b, SectorMeshGeometry.Vertex c, int maxTriangles)
			{
				if (!m_open.TryGetValue(materialId, out Chunk chunk) || chunk.geometry.TriangleCount >= maxTriangles)
				{
					chunk?.geometry.Seal();
					chunk = new Chunk { material = material, materialId = materialId };
					chunks.Add(chunk);
					m_open[materialId] = chunk;
				}

				chunk.geometry.Add(a, b, c);
			}

			public List<Chunk> Take(EntityId materialId)
			{
				List<Chunk> taken = chunks.Where(c => c.materialId == materialId).ToList();
				chunks.RemoveAll(c => c.materialId == materialId);
				m_open.Remove(materialId);
				return taken;
			}
		}

		private sealed class RenderSector
		{
			public Vector3Int cell;
			public int order;
			public int triangles;
			public readonly List<(Mesh mesh, Material[] materials)> meshes = new();
		}

		private readonly HashSet<EntityId> m_renderSources = new();
		private readonly HashSet<EntityId> m_colliderSources = new();
		private readonly Dictionary<EntityId, Mesh> m_generatedColliders = new();
		private readonly List<Mesh> m_meshes = new();
		private readonly Dictionary<(string group, Vector3Int cell), Bucket> m_buckets = new();
		private readonly List<Bucket> m_bucketOrder = new();
		private readonly List<RenderSector> m_renderSectors = new();
		private readonly Stopwatch m_yieldTimer = new();
		private Scene m_scene;
		public Transform Root { get; private set; }
		public int SourceRenderers { get; private set; }
		public int SourceColliders { get; private set; }
		public int OutputMeshes { get; private set; }
		public int OutputLodMeshes { get; private set; }
		public int OutputSubMeshes { get; private set; }
		public int OutputMaterialGroups { get; private set; }
		public int OutputColliders { get; private set; }
		public int MergedPieces { get; private set; }
		public int InputTriangles { get; private set; }
		public int OutputBaseTriangles { get; private set; }

		public bool SuppressRenderer(GameObject go)
		{
			return m_renderSources.Contains(go.GetEntityId());
		}

		public Mesh ColliderMesh(GameObject go, Mesh fallback)
		{
			if (m_generatedColliders.TryGetValue(go.GetEntityId(), out Mesh mesh))
			{
				return mesh;
			}

			return m_colliderSources.Contains(go.GetEntityId()) ? null : fallback;
		}

		public static bool IsEligible(Transform transform)
		{
			if (!transform.gameObject.activeInHierarchy || transform.GetComponentInParent<Rigidbody>(includeInactive: true) != null ||
				transform.GetComponentInParent<Animator>(includeInactive: true) != null || transform.GetComponentInParent<Animation>(includeInactive: true) != null ||
				transform.GetComponentInParent<LODGroup>(includeInactive: true) != null)
			{
				return false;
			}

			// Road and Material do not prevent merging: the surface is part of the sector key, an overridden material is a separate submesh
			// (a variant with layer vertex colors is also a separate key, see AddMesh).
			for (Transform t = transform; t != null; t = t.parent)
			{
				if (t.CompareTag("Garbage") || t.GetComponents<Component>().Any(c => c is IMarkerDataSource marker && marker.MarkerHead != "Road" &&
					marker.MarkerHead != RenderCoreMaterialMarkerSettings.MarkerHead))
				{
					return false;
				}
			}

			return true;
		}

		public static Bounds WorldBounds(Mesh mesh, Matrix4x4 matrix)
		{
			Bounds b = mesh.bounds;
			var result = new Bounds(matrix.MultiplyPoint3x4(b.min), Vector3.zero);

			for (int i = 0; i < 8; i++)
			{
				result.Encapsulate(matrix.MultiplyPoint3x4(new Vector3(
					(i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z)));
			}

			return result;
		}

		public async Task BuildAsync(IEnumerable<Transform> roots, BuildOptimizationSettings settings, CancellationToken token)
		{
			if (Root != null)
			{
				throw new InvalidOperationException("Optimization stage already built.");
			}

			BuildOptimizationSettings s = settings.Snapshot();

			if (!s.enabled)
			{
				return;
			}

			EnsureMeshOptimizerAvailable();
			m_scene = EditorSceneManager.NewPreviewScene();
			var root = new GameObject("Export sectors") { hideFlags = HideFlags.HideAndDontSave };
			SceneManager.MoveGameObjectToScene(root, m_scene);
			Root = root.transform;
			m_yieldTimer.Restart();

			foreach (Transform t in roots.SelectMany(r => r.GetComponentsInChildren<Transform>(includeInactive: false)))
			{
				token.ThrowIfCancellationRequested();

				if (!IsEligible(t))
				{
					continue;
				}

				await YieldIfNeededAsync(token);

				if (s.sectorColliders)
				{
					CollectCollider(t, s, token);
				}

				if (s.sectorRenderMeshes)
				{
					CollectRenderer(t, s, token);
				}
			}

			MergeSmallPieces(s);

			foreach (Bucket bucket in m_bucketOrder)
			{
				Flush(bucket, s, token);
				await YieldIfNeededAsync(token);
			}

			m_buckets.Clear();
			m_bucketOrder.Clear();
			AssignMaterialGroups();
			LogSummary();
		}

		private static void EnsureMeshOptimizerAvailable()
		{
			try
			{
				MeshOptimizerNative.Optimize(new[] { 0, 1, 2 }, vertexCount: 3);
			}
			catch (Exception e) when (e is DllNotFoundException || e is BadImageFormatException || e is EntryPointNotFoundException)
			{
				throw new InvalidOperationException("meshoptimizer is unavailable for this Editor platform. Install its native Editor library or disable build optimization.", e);
			}
		}

		private void CollectCollider(Transform transform, BuildOptimizationSettings settings, CancellationToken token)
		{
			MeshCollider[] colliders = transform.GetComponents<MeshCollider>();

			// The current source collector supports one mesh collider per object.
			if (colliders.Length != 1 || !colliders[0].enabled || colliders[0].isTrigger || colliders[0].convex ||
				colliders[0].sharedMesh == null)
			{
				return;
			}

			MeshCollider c = colliders[0];

			if (!CanRead(c.sharedMesh, c))
			{
				return;
			}

			AddMesh(c.sharedMesh, transform, null, c, settings, token);
			m_colliderSources.Add(transform.gameObject.GetEntityId());
			SourceColliders++;
		}

		private void CollectRenderer(Transform transform, BuildOptimizationSettings settings, CancellationToken token)
		{
			MeshRenderer renderer = transform.GetComponent<MeshRenderer>();
			MeshFilter filter = transform.GetComponent<MeshFilter>();

			if (renderer == null || !renderer.enabled || filter == null || filter.sharedMesh == null)
			{
				return;
			}

			Mesh mesh = filter.sharedMesh;

			if (renderer.HasPropertyBlock() || (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 65534) ||
				renderer.sharedMaterials.Length != mesh.subMeshCount || renderer.sharedMaterials.Any(m => m == null || m.renderQueue >= 3000) ||
				RenderCoreMaterialOverrides.Resolve(transform.gameObject, renderer.sharedMaterials).Any(RenderCoreMaterialOverrides.IsTransparent))
			{
				return;
			}

			if (!CanRead(mesh, renderer))
			{
				return;
			}

			AddMesh(mesh, transform, renderer, null, settings, token);
			m_renderSources.Add(transform.gameObject.GetEntityId());
			SourceRenderers++;
		}

		private void LogSummary()
		{
			Debug.Log($"Build optimization: {SourceRenderers} renderers, {SourceColliders} colliders -> {OutputMeshes} sector render meshes " +
				$"({OutputMeshes + OutputLodMeshes} meshes with LODs, {OutputSubMeshes} submeshes, {OutputMaterialGroups} material groups), " +
				$"{OutputColliders} sector colliders; {MergedPieces} small pieces merged into neighbour sectors; " +
				$"base triangles {InputTriangles} -> {OutputBaseTriangles}. Source scene unchanged.");
		}

		private async Task YieldIfNeededAsync(CancellationToken token)
		{
			if (m_yieldTimer.ElapsedMilliseconds < YieldIntervalMilliseconds)
			{
				return;
			}

			await Task.Delay(1, token);
			m_yieldTimer.Restart();
		}

		private static bool CanRead(Mesh mesh, Component context)
		{
			if (!mesh.isReadable || Enumerable.Range(0, mesh.subMeshCount).Any(i => mesh.GetTopology(i) != MeshTopology.Triangles))
			{
				Debug.LogWarning($"Optimization skipped '{context.name}': mesh must be readable and use triangle topology. Original export is retained.", context);
				return false;
			}

			return true;
		}

		private void AddMesh(Mesh mesh, Transform transform, MeshRenderer renderer, MeshCollider collider,
			BuildOptimizationSettings s, CancellationToken token)
		{
			bool physics = collider != null;
			Matrix4x4 matrix = transform.localToWorldMatrix;
			Matrix4x4 normalMatrix = matrix.inverse.transpose;
			bool flipped = matrix.determinant < 0;
			Vector3[] positions = mesh.vertices;
			Vector3[] normals = mesh.normals;
			Vector2[] uv = mesh.uv;
			Color[] colors = mesh.colors;
			var vertices = new SectorMeshGeometry.Vertex[positions.Length];

			for (int i = 0; i < vertices.Length; i++)
			{
				Vector3 p = matrix.MultiplyPoint3x4(positions[i]);

				if (!float.IsFinite(p.x) || !float.IsFinite(p.y) || !float.IsFinite(p.z) || p.magnitude > 10000000)
				{
					throw new InvalidOperationException($"Invalid or extreme vertex coordinates in '{mesh.name}'.");
				}

				vertices[i] = new SectorMeshGeometry.Vertex
				{
					position = p,
					normal = !physics && normals.Length == positions.Length ? normalMatrix.MultiplyVector(normals[i]).normalized : Vector3.zero,
					uv = !physics && uv.Length == positions.Length ? uv[i] : Vector2.zero,
					color = !physics && colors.Length == positions.Length ? colors[i] : Color.white
				};
			}

			Material[] materials = physics ? null : RenderCoreMaterialOverrides.Resolve(transform.gameObject, renderer.sharedMaterials);
			// Material is not part of the render sector key: the cell's materials become submeshes of one mesh.
			string compatibility = physics
				? $"C:{transform.gameObject.layer}:{(collider.sharedMaterial != null ? collider.sharedMaterial.GetEntityId() : EntityId.None)}:{collider.cookingOptions}"
				: $"R:{transform.gameObject.layer}:{renderer.shadowCastingMode}:{renderer.receiveShadows}:{renderer.renderingLayerMask}:{renderer.motionVectorGenerationMode}:{renderer.lightProbeUsage}:{renderer.reflectionProbeUsage}";

			// Except layer vertex colors: the client does not repaint a LayerBlend mesh white, so in a shared mesh vertex color would tint the
			// emission of neighbouring objects. LayerBlend objects merge only with each other; the key of the others is unchanged.
			if (!physics && materials.Any(material => RenderCoreMaterialOverrides.GetVertexColorUsage(material) == ModRenderCoreVertexColors.LayerBlend))
			{
				compatibility += ":vertexColors:" + ModRenderCoreVertexColors.LayerBlend;
			}

			if (!s.mergeCompatibleMeshes)
			{
				compatibility += ":" + transform.GetEntityId();
			}

			IMarkerDataSource surface = transform.GetComponents<Component>().OfType<IMarkerDataSource>().FirstOrDefault(m => m.MarkerHead == "Road");
			compatibility += ":surface:" + (surface is Component component ? component.GetEntityId() : EntityId.None);
			float size = physics ? s.colliderSectorSize : s.sectorSize;
			int maxTriangles = physics ? s.colliderMaxTriangles : s.maxTriangles;

			for (int sub = 0; sub < mesh.subMeshCount; sub++)
			{
				Material material = physics ? null : materials[sub];
				EntityId materialId = material != null ? material.GetEntityId() : EntityId.None;

				void Emit(Vector3Int cell, SectorMeshGeometry.Vertex a, SectorMeshGeometry.Vertex b, SectorMeshGeometry.Vertex c)
				{
					if (!m_buckets.TryGetValue((compatibility, cell), out Bucket bucket))
					{
						bucket = new Bucket { group = compatibility, cell = cell, collider = physics, renderer = renderer, surface = surface };
						m_buckets.Add((compatibility, cell), bucket);
						m_bucketOrder.Add(bucket);
					}

					bucket.Add(material, materialId, a, b, c, maxTriangles);
				}

				// One delegate per submesh, not per triangle.
				Action<Vector3Int, SectorMeshGeometry.Vertex, SectorMeshGeometry.Vertex, SectorMeshGeometry.Vertex> emit = Emit;
				int[] indices = mesh.GetTriangles(sub);
				InputTriangles += indices.Length / 3;

				for (int i = 0; i < indices.Length; i += 3)
				{
					token.ThrowIfCancellationRequested();
					SectorMeshGeometry.Partition(vertices[indices[i]], vertices[indices[i + (flipped ? 2 : 1)]], vertices[indices[i + (flipped ? 1 : 2)]], size, emit, token);
				}
			}
		}

		/// <summary>
		/// A material piece below the threshold (an object trimmed at the cell border) moves to a neighbouring sector of the same compatibility
		/// group that has at least the threshold of this material, so no extra submesh (draw call) appears. Without such a neighbour, if the
		/// whole sector is below the threshold, it moves to the largest neighbouring sector to avoid a separate mesh with LODs.
		/// Pieces move only into sectors that are stable by the threshold, so there are no transfer chains per material.
		/// </summary>
		private void MergeSmallPieces(BuildOptimizationSettings s)
		{
			int min = s.minSectorTriangles;

			if (min <= 0)
			{
				return;
			}

			foreach (Bucket bucket in m_bucketOrder)
			{
				int maxTriangles = bucket.collider ? s.colliderMaxTriangles : s.maxTriangles;

				foreach (EntityId materialId in bucket.chunks.Select(c => c.materialId).Distinct().ToList())
				{
					int count = bucket.MaterialTriangles(materialId);

					if (count == 0 || count >= min)
					{
						continue;
					}

					Bucket target = FindNeighbour(bucket, b => b.MaterialTriangles(materialId), min);

					if (target == null && bucket.TriangleCount < min)
					{
						target = FindNeighbour(bucket, b => b.TriangleCount, min);
					}

					if (target == null)
					{
						continue;
					}

					foreach (Chunk chunk in bucket.Take(materialId))
					{
						IReadOnlyList<SectorMeshGeometry.Vertex> vertices = chunk.geometry.Vertices;
						IReadOnlyList<int> indices = chunk.geometry.Indices;

						for (int i = 0; i < indices.Count; i += 3)
						{
							target.Add(chunk.material, materialId, vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]], maxTriangles);
						}
					}

					MergedPieces++;
				}
			}
		}

		private Bucket FindNeighbour(Bucket bucket, Func<Bucket, int> score, int min)
		{
			Bucket best = null;
			int bestScore = min - 1;

			for (int dx = -1; dx <= 1; dx++)
			{
				for (int dy = -1; dy <= 1; dy++)
				{
					for (int dz = -1; dz <= 1; dz++)
					{
						if (dx == 0 && dy == 0 && dz == 0)
						{
							continue;
						}

						if (!m_buckets.TryGetValue((bucket.group, bucket.cell + new Vector3Int(dx, dy, dz)), out Bucket neighbour))
						{
							continue;
						}

						int value = score(neighbour);

						if (value > bestScore)
						{
							best = neighbour;
							bestScore = value;
						}
					}
				}
			}

			return best;
		}

		/// <summary>
		/// Sector pieces are packed into meshes (first-fit decreasing up to the triangle limit): a whole material is one submesh, so draw calls
		/// do not grow and there are no more meshes than with a mesh per material.
		/// </summary>
		private static List<List<Chunk>> Pack(List<Chunk> chunks, int maxTriangles)
		{
			var bins = new List<List<Chunk>>();
			var counts = new List<int>();

			foreach (Chunk chunk in chunks.Where(c => c.geometry.TriangleCount > 0).OrderByDescending(c => c.geometry.TriangleCount))
			{
				int count = chunk.geometry.TriangleCount;
				int bin = counts.FindIndex(used => used + count <= maxTriangles);

				if (bin < 0)
				{
					bins.Add(new List<Chunk>());
					counts.Add(0);
					bin = bins.Count - 1;
				}

				bins[bin].Add(chunk);
				counts[bin] += count;
			}

			return bins;
		}

		private void Flush(Bucket bucket, BuildOptimizationSettings s, CancellationToken token)
		{
			float size = bucket.collider ? s.colliderSectorSize : s.sectorSize;
			Vector3 origin = (Vector3)bucket.cell * size;

			foreach (List<Chunk> bin in Pack(bucket.chunks, bucket.collider ? s.colliderMaxTriangles : s.maxTriangles))
			{
				token.ThrowIfCancellationRequested();
				string name = $"Sector_{bucket.cell.x}_{bucket.cell.y}_{bucket.cell.z}_{m_meshes.Count}";
				Mesh mesh = SectorMeshGeometry.Create(name, origin, bucket.collider, bin.Select(c => c.geometry).ToList());
				m_meshes.Add(mesh);
				byte[] locks = SectorMeshGeometry.LockSectorBorders(mesh, size);
				GameObject go = CreateSectorObject(name, origin, bucket);

				if (bucket.collider)
				{
					CreateColliderSector(go, mesh, locks, s);
				}
				else
				{
					CreateRenderSector(go, mesh, bin.Select(c => c.material).ToArray(), bucket, locks, s, token);
				}
			}
		}

		private GameObject CreateSectorObject(string name, Vector3 origin, Bucket bucket)
		{
			var go = new GameObject(name);
			go.transform.SetParent(Root, worldPositionStays: false);
			go.transform.position = origin;

			if (bucket.surface != null)
			{
				go.AddComponent<ExportSurfaceMarker>().source = bucket.surface;
			}

			return go;
		}

		private void CreateColliderSector(GameObject go, Mesh mesh, byte[] locks, BuildOptimizationSettings settings)
		{
			if (settings.simplifyColliders)
			{
				int[][] indices = MeshOptimizerNative.Simplify(mesh, settings.colliderTriangleRatio, settings.colliderErrorMeters,
					collider: true, locks);
				mesh = SectorMeshGeometry.Compact(mesh, indices, go.name + "_collision");
				m_meshes.Add(mesh);
			}

			OutputBaseTriangles += SectorMeshGeometry.TriangleCount(mesh);
			m_generatedColliders.Add(go.GetEntityId(), mesh);
			OutputColliders++;
		}

		private void CreateRenderSector(
			GameObject go,
			Mesh mesh,
			Material[] materials,
			Bucket bucket,
			byte[] locks,
			BuildOptimizationSettings settings,
			CancellationToken token)
		{
			int baseTriangles = SectorMeshGeometry.TriangleCount(mesh);
			OutputBaseTriangles += baseTriangles;
			var sector = new RenderSector { cell = bucket.cell, order = m_renderSectors.Count, triangles = baseTriangles };
			sector.meshes.Add((mesh, materials));
			m_renderSectors.Add(sector);
			OutputMeshes++;
			OutputSubMeshes += materials.Length;

			if (settings.generateSectorLods)
			{
				AddSectorLods(go, sector, bucket, locks, settings, token);
			}
			else
			{
				AddRenderer(go, mesh, bucket, materials);
			}
		}

		/// <summary>
		/// The LOD0 renderer lives on a child as well: a renderer on the group object would export its mesh twice.
		/// </summary>
		private void AddSectorLods(
			GameObject go,
			RenderSector sector,
			Bucket bucket,
			byte[] locks,
			BuildOptimizationSettings settings,
			CancellationToken token)
		{
			(Mesh mesh, Material[] materials) = sector.meshes[0];
			// The group object keeps the source layer, as a sector without LODs does
			go.layer = bucket.renderer.gameObject.layer;
			var levels = new List<LOD>();
			LODGroup group = go.AddComponent<LODGroup>();
			group.fadeMode = LODFadeMode.None;
			var child = new GameObject("LOD0");
			child.transform.SetParent(go.transform, worldPositionStays: false);
			levels.Add(new LOD(0.6f, new Renderer[] { AddRenderer(child, mesh, bucket, materials) }));
			int lastCount = sector.triangles;

			for (int level = 1; level <= settings.lodLevels; level++)
			{
				token.ThrowIfCancellationRequested();
				int[][] indices = MeshOptimizerNative.Simplify(mesh, Mathf.Pow(settings.lodTriangleRatio, level), settings.lodErrorMeters * level,
					collider: false, locks);
				int count = indices.Sum(i => i.Length) / 3;

				if (count >= lastCount)
				{
					continue;
				}

				Mesh lodMesh = SectorMeshGeometry.Compact(mesh, indices, go.name + "_LOD" + level);
				m_meshes.Add(lodMesh);
				sector.meshes.Add((lodMesh, materials));
				OutputLodMeshes++;
				child = new GameObject("LOD" + level);
				child.transform.SetParent(go.transform, worldPositionStays: false);
				levels.Add(new LOD(0.6f * Mathf.Pow(0.4f, level), new Renderer[] { AddRenderer(child, lodMesh, bucket, materials) }));
				lastCount = count;
			}

			LOD last = levels[levels.Count - 1];
			last.screenRelativeTransitionHeight = 0;
			levels[levels.Count - 1] = last;
			group.SetLODs(levels.ToArray());
			group.RecalculateBounds();
		}

		/// <summary>
		/// Sectors (with all LODs) are assigned to material groups: neighbouring cell blocks in a row, up to the triangle budget.
		/// A group's library is all materials of its sectors; the runtime creates a material per (group, material) pair, so there are few
		/// groups rather than one per cell material combination.
		/// </summary>
		private void AssignMaterialGroups()
		{
			List<RenderSector> ordered = m_renderSectors
				.OrderBy(r => r.cell.x >> GroupBlockShift).ThenBy(r => r.cell.z >> GroupBlockShift)
				.ThenBy(r => r.cell.x).ThenBy(r => r.cell.z).ThenBy(r => r.cell.y).ThenBy(r => r.order).ToList();
			int start = 0;

			while (start < ordered.Count)
			{
				int end = start;
				int triangles = 0;

				do
				{
					triangles += ordered[end].triangles;
					end++;
				}
				while (end < ordered.Count && triangles + ordered[end].triangles <= GroupTriangleBudget);

				List<RenderSector> sectors = ordered.GetRange(start, end - start);
				var library = new List<Material>();
				var seen = new HashSet<EntityId>();

				foreach (RenderSector sector in sectors)
				{
					foreach (Material material in sector.meshes[0].materials)
					{
						if (seen.Add(material.GetEntityId()))
						{
							library.Add(material);
						}
					}
				}

				Material[] libraryArray = library.ToArray();

				foreach (RenderSector sector in sectors)
				{
					foreach ((Mesh mesh, Material[] materials) sectorMesh in sector.meshes)
					{
						MeshExportUtility.SetMaterialLibrary(sectorMesh.mesh, libraryArray);
					}
				}

				OutputMaterialGroups++;
				start = end;
			}

			m_renderSectors.Clear();
		}

		private static MeshRenderer AddRenderer(GameObject go, Mesh mesh, Bucket bucket, Material[] materials)
		{
			go.layer = bucket.renderer.gameObject.layer;
			go.AddComponent<MeshFilter>().sharedMesh = mesh;
			MeshRenderer renderer = go.AddComponent<MeshRenderer>();
			renderer.sharedMaterials = materials;
			renderer.shadowCastingMode = bucket.renderer.shadowCastingMode;
			renderer.receiveShadows = bucket.renderer.receiveShadows;
			renderer.renderingLayerMask = bucket.renderer.renderingLayerMask;
			return renderer;
		}

		public void Dispose()
		{
			if (m_scene.IsValid())
			{
				EditorSceneManager.ClosePreviewScene(m_scene);
			}

			foreach (Mesh mesh in m_meshes)
			{
				MeshExportUtility.RemoveMaterialLibrary(mesh);

				if (mesh != null)
				{
					Object.DestroyImmediate(mesh);
				}
			}

			m_meshes.Clear();
			m_buckets.Clear();
			m_bucketOrder.Clear();
			m_renderSectors.Clear();
			m_scene = default;
			Root = null;
		}
	}
}
