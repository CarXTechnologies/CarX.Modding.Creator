using System;
using System.Collections.Generic;
using System.Linq;
using CarX.Modding.Creator.Runtime;
using UnityEditor;
using UnityEngine;

namespace CarX.Modding.Creator.Editor
{
	/// <summary>
	/// Bakes the Motion marker of a Rigidbody: samples the root Transform curves of its clip into world poses.
	/// </summary>
	public static class RigidbodyMotionBaker
	{
		/// <summary>The Motion marker settings on the object itself, or null when it has none.</summary>
		public static RigidbodyMotionMarkerSettings FindSettings(Component target, Func<Transform, bool> excluded = null)
		{
			if (target == null || (excluded != null && excluded(target.transform)))
			{
				return null;
			}

			foreach (MonoBehaviour component in target.GetComponents<MonoBehaviour>())
			{
				if (component is IMarkerDataSource marker && component.enabled &&
					marker.MarkerHead == RigidbodyMotionMarkerSettings.MarkerHead &&
					marker.MarkerData is RigidbodyMotionMarkerSettings settings)
				{
					return settings;
				}
			}

			return null;
		}

		/// <summary>Curves of the clip that the sampler applies to the body: position and rotation of the root.</summary>
		public static bool IsRootPoseBinding(EditorCurveBinding binding) =>
			string.IsNullOrEmpty(binding.path) && binding.type == typeof(Transform) &&
			(binding.propertyName.StartsWith("m_LocalPosition.", StringComparison.Ordinal) ||
			 binding.propertyName.StartsWith("m_LocalRotation.", StringComparison.Ordinal) ||
			 binding.propertyName.StartsWith("localEulerAnglesRaw.", StringComparison.Ordinal) ||
			 binding.propertyName.StartsWith("localEulerAngles.", StringComparison.Ordinal) ||
			 binding.propertyName.StartsWith("localEulerAnglesBaked.", StringComparison.Ordinal));

		/// <summary>Curves the bake ignores: other objects, other components, scale and object references.</summary>
		public static IEnumerable<EditorCurveBinding> GetIgnoredBindings(AnimationClip clip) =>
			AnimationUtility.GetCurveBindings(clip).Where(binding => !IsRootPoseBinding(binding))
				.Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip));

		public static RigidbodyMotionInstance Bake(Rigidbody body, RigidbodyMotionMarkerSettings settings, int rigidbodyId)
		{
			AnimationClip clip = settings?.clip;
			if (clip == null)
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}' has no animation clip.");
			}

			if (clip.humanMotion)
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}': humanoid clip '{clip.name}' cannot move a Rigidbody. Use a generic clip.");
			}

			if (!AnimationUtility.GetCurveBindings(clip).Any(IsRootPoseBinding))
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}': clip '{clip.name}' does not animate the position or rotation of the object itself.");
			}

			float duration = clip.length;
			if (!float.IsFinite(duration) || duration <= 0 || duration > RigidbodyMotionInstance.MaxDuration)
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}': clip '{clip.name}' must last more than 0 and at most {RigidbodyMotionInstance.MaxDuration} s.");
			}

			if (!float.IsFinite(settings.speed) || settings.speed <= 0 || settings.speed > RigidbodyMotionInstance.MaxSpeed)
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}': playback speed must be above 0 and at most {RigidbodyMotionInstance.MaxSpeed}.");
			}

			int rate = Mathf.Clamp(settings.samplesPerSecond, 10, 120);
			int count = Mathf.Max(RigidbodyMotionInstance.MinSampleCount, Mathf.RoundToInt(duration * rate) + 1);
			if (count > RigidbodyMotionInstance.MaxSampleCount)
			{
				throw new InvalidOperationException($"Motion marker on '{body.name}': {count} samples exceed {RigidbodyMotionInstance.MaxSampleCount}. Lower Samples Per Second or shorten the clip.");
			}

			var result = new RigidbodyMotionInstance
			{
				rigidbodyId = rigidbodyId,
				duration = duration,
				speed = settings.speed,
				phase = Mathf.Clamp01(settings.phase),
				positions = new Vector3[count],
				rotations = new Quaternion[count]
			};

			// The clip is sampled on a bare stand-in with the body's parent and local pose, so the scene is not touched and
			// only the root Transform curves bind. The parent does not move (validation), so its pose converts to world space.
			Transform source = body.transform;
			var proxy = new GameObject("Motion bake") { hideFlags = HideFlags.HideAndDontSave };
			try
			{
				Transform transform = proxy.transform;
				transform.SetParent(source.parent, false);
				transform.SetLocalPositionAndRotation(source.localPosition, source.localRotation);
				transform.localScale = source.localScale;
				for (int i = 0; i < count; i++)
				{
					float time = duration * i / (count - 1);
					clip.SampleAnimation(proxy, time);
					result.positions[i] = transform.position;
					result.rotations[i] = transform.rotation.normalized;
				}
			}
			finally
			{
				UnityEngine.Object.DestroyImmediate(proxy);
			}

			return result;
		}
	}
}
