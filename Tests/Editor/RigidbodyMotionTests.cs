using System.Collections.Generic;
using System.IO;
using System.Linq;
using CarX.Modding.Creator.Editor;
using CarX.Modding.Creator.Runtime;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CarX.Modding.Creator.Tests
{
	public class RigidbodyMotionTests
	{
		private readonly List<Object> m_created = new();

		[TearDown]
		public void TearDown()
		{
			foreach (Object obj in m_created)
			{
				if (obj != null)
				{
					Object.DestroyImmediate(obj);
				}
			}

			m_created.Clear();
		}

		[Test]
		public void HierarchyWithMotionRoundTripsThroughBinary()
		{
			StaticHierarchyMeta source = CreateHierarchy(CreateMotion());

			StaticHierarchyMeta result = BinaryModData.Read<StaticHierarchyMeta>(BinaryModData.Write(source));

			Assert.AreEqual(1, result.motions.Count);
			RigidbodyMotionInstance motion = result.motions[0];
			Assert.AreEqual(1, motion.rigidbodyId);
			Assert.AreEqual(2f, motion.duration);
			Assert.AreEqual(0.5f, motion.speed);
			Assert.AreEqual(0.25f, motion.phase);
			CollectionAssert.AreEqual(source.motions[0].positions, motion.positions);
			CollectionAssert.AreEqual(source.motions[0].rotations, motion.rotations);
		}

		[Test]
		public void OlderClientSkipsMotionAndKeepsBodies()
		{
			StaticHierarchyMeta source = CreateHierarchy(CreateMotion());

			SchemaOld.StaticHierarchyMeta result = BinaryModData.Read<SchemaOld.StaticHierarchyMeta>(BinaryModData.Write(source));

			Assert.AreEqual(1, result.rigidbodies.Count);
			Assert.AreEqual("press", result.rigidbodies[0].name);
		}

		[Test]
		public void HierarchyPublishedBeforeMotionHasNoMotion()
		{
			var older = new SchemaOld.StaticHierarchyMeta { id = "old", version = "1", staticObjects = new List<StaticInstance>(), rigidbodies = new List<RigidbodyInstance>() };

			foreach (byte[] bytes in new[] { BinaryModData.Write(older), LegacyBinaryModDataWriter.Write(older) })
			{
				StaticHierarchyMeta result = BinaryModData.Read<StaticHierarchyMeta>(bytes);
				Assert.IsTrue(result.motions == null || result.motions.Count == 0);
			}

			StaticHierarchyMeta json = JsonUtility.FromJson<StaticHierarchyMeta>(JsonUtility.ToJson(older));
			Assert.IsTrue(json.motions == null || json.motions.Count == 0);
		}

		[Test]
		public void MotionStaysOutsideBodyDefinition()
		{
			// Room replication hashes BinaryModData.Write(RigidbodyInstance): a motion field there would change the digest of every map.
			Assert.IsNull(typeof(RigidbodyInstance).GetField("motion"));
			Assert.IsNotNull(typeof(StaticHierarchyMeta).GetField(nameof(StaticHierarchyMeta.motions)));
		}

		[Test]
		public void ClipTimeLoopsWithSpeedAndPhase()
		{
			Assert.AreEqual(0.5, RigidbodyMotionInstance.GetClipTime(1, 2, 0.5f, 0), 1e-9);
			Assert.AreEqual(1.0, RigidbodyMotionInstance.GetClipTime(1, 2, 0.5f, 0.25f), 1e-9);
			Assert.AreEqual(0.0, RigidbodyMotionInstance.GetClipTime(4, 2, 1, 0), 1e-9);
			Assert.AreEqual(1.5, RigidbodyMotionInstance.GetClipTime(-0.5, 2, 1, 0), 1e-9);
			// Server time in seconds since the epoch keeps sub-millisecond resolution.
			Assert.AreEqual(0.25, RigidbodyMotionInstance.GetClipTime(1_700_000_000.25, 1, 1, 0), 1e-6);
		}

		[Test]
		public void EvaluateInterpolatesBetweenSamples()
		{
			RigidbodyMotionInstance motion = CreateMotion();

			// Five samples over 2 s: 0.25 s is halfway between the first two.
			RigidbodyMotionInstance.Evaluate(motion.positions, motion.rotations, motion.duration, 0.25, out Vector3 position, out Quaternion rotation);
			Assert.That(Vector3.Distance(new Vector3(0, 0.5f, 0), position), Is.LessThan(1e-5f));
			Assert.That(Quaternion.Angle(Quaternion.Euler(0, 45, 0), rotation), Is.LessThan(0.01f));

			RigidbodyMotionInstance.Evaluate(motion.positions, motion.rotations, motion.duration, motion.duration, out position, out _);
			Assert.That(Vector3.Distance(motion.positions[^1], position), Is.LessThan(1e-5f));
		}

		[Test]
		public void EvaluateTakesShortestRotation()
		{
			var positions = new[] { Vector3.zero, Vector3.zero };
			Quaternion q = Quaternion.Euler(0, 10, 0);
			var rotations = new[] { q, new Quaternion(-q.x, -q.y, -q.z, -q.w) };

			RigidbodyMotionInstance.Evaluate(positions, rotations, 1, 0.5, out _, out Quaternion rotation);

			Assert.That(Quaternion.Angle(q, rotation), Is.LessThan(0.01f));
		}

		[Test]
		public void ValidateRejectsBrokenMotion()
		{
			CreateMotion().Validate(1);
			Assert.Throws<InvalidDataException>(() => CreateMotion().Validate(0));
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.speed = 0; m.Validate(1); });
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.phase = 1.5f; m.Validate(1); });
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.duration = float.NaN; m.Validate(1); });
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.rotations = m.rotations.Take(2).ToArray(); m.Validate(1); });
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.positions[1].x = float.PositiveInfinity; m.Validate(1); });
			Assert.Throws<InvalidDataException>(() => { RigidbodyMotionInstance m = CreateMotion(); m.rotations[1] = new Quaternion(1, 1, 0, 0); m.Validate(1); });
		}

		[Test]
		public void BakeSamplesRootCurvesInWorldSpaceWithoutTouchingScene()
		{
			Transform parent = Track(new GameObject("Parent")).transform;
			parent.SetPositionAndRotation(new Vector3(10, 0, 0), Quaternion.Euler(0, 90, 0));
			GameObject target = Track(new GameObject("Press"));
			target.transform.SetParent(parent, false);
			target.transform.localPosition = new Vector3(0, 4, 0);
			Rigidbody body = target.AddComponent<Rigidbody>();

			AnimationClip clip = Track(new AnimationClip());
			AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.y"), AnimationCurve.Linear(0, 4, 1, 2));
			AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.z"), AnimationCurve.Linear(0, 0, 1, 1));
			var settings = new RigidbodyMotionMarkerSettings { clip = clip, samplesPerSecond = 10, speed = 0.7f, phase = 0.1f };

			RigidbodyMotionInstance motion = RigidbodyMotionBaker.Bake(body, settings, 3);

			Assert.AreEqual(3, motion.rigidbodyId);
			Assert.AreEqual(1f, motion.duration, 1e-6f);
			Assert.AreEqual(0.7f, motion.speed);
			Assert.AreEqual(0.1f, motion.phase);
			Assert.AreEqual(11, motion.positions.Length);
			// Local +Z of a parent turned 90 degrees around Y is world +X.
			Assert.That(Vector3.Distance(new Vector3(10, 4, 0), motion.positions[0]), Is.LessThan(1e-4f));
			Assert.That(Vector3.Distance(new Vector3(10.5f, 3, 0), motion.positions[5]), Is.LessThan(1e-4f));
			Assert.That(Vector3.Distance(new Vector3(11, 2, 0), motion.positions[10]), Is.LessThan(1e-4f));
			Assert.That(Quaternion.Angle(parent.rotation, motion.rotations[5]), Is.LessThan(0.01f));
			motion.Validate(3);
			Assert.AreEqual(new Vector3(0, 4, 0), target.transform.localPosition);
		}

		[Test]
		public void LoopIsClosedWhenLastPoseMatchesFirst()
		{
			RigidbodyMotionInstance motion = CreateMotion();
			Assert.IsTrue(motion.isLoopClosed);

			motion.positions[^1] = new Vector3(0, 0.1f, 0);
			Assert.IsFalse(motion.isLoopClosed);

			motion = CreateMotion();
			motion.rotations[^1] = Quaternion.Euler(0, 5, 0);
			Assert.IsFalse(motion.isLoopClosed);
		}

		[Test]
		public void BakeRejectsClipWithoutRootPose()
		{
			Rigidbody body = Track(new GameObject("Body")).AddComponent<Rigidbody>();
			AnimationClip clip = Track(new AnimationClip());
			AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Child", typeof(Transform), "m_LocalPosition.y"), AnimationCurve.Linear(0, 0, 1, 1));

			Assert.Throws<System.InvalidOperationException>(() => RigidbodyMotionBaker.Bake(body, new RigidbodyMotionMarkerSettings { clip = clip }, 1));
			Assert.Throws<System.InvalidOperationException>(() => RigidbodyMotionBaker.Bake(body, new RigidbodyMotionMarkerSettings(), 1));
		}

		[Test]
		public void BakeRejectsSpeedTheClientRejects()
		{
			Rigidbody body = Track(new GameObject("Body")).AddComponent<Rigidbody>();
			AnimationClip clip = Track(new AnimationClip());
			AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.y"), AnimationCurve.Linear(0, 0, 1, 1));

			foreach (float speed in new[] { 0f, -1f, RigidbodyMotionInstance.MaxSpeed + 1, float.NaN })
			{
				Assert.Throws<System.InvalidOperationException>(() => RigidbodyMotionBaker.Bake(body, new RigidbodyMotionMarkerSettings { clip = clip, speed = speed }, 1), speed.ToString());
			}

			RigidbodyMotionInstance motion = RigidbodyMotionBaker.Bake(body, new RigidbodyMotionMarkerSettings { clip = clip, speed = RigidbodyMotionInstance.MaxSpeed }, 1);
			Assert.DoesNotThrow(() => motion.Validate(1));
		}

		[Test]
		public void BakeAcceptsLongestClipAtHighestRate()
		{
			Rigidbody body = Track(new GameObject("Body")).AddComponent<Rigidbody>();
			AnimationClip clip = Track(new AnimationClip());
			AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.y"), AnimationCurve.Linear(0, 0, RigidbodyMotionInstance.MaxDuration, 1));

			RigidbodyMotionInstance motion = RigidbodyMotionBaker.Bake(body, new RigidbodyMotionMarkerSettings { clip = clip, samplesPerSecond = 120 }, 1);

			Assert.AreEqual(RigidbodyMotionInstance.MaxSampleCount, motion.positions.Length);
			Assert.DoesNotThrow(() => motion.Validate(1));
		}

		private T Track<T>(T obj) where T : Object
		{
			m_created.Add(obj);
			return obj;
		}

		private static RigidbodyMotionInstance CreateMotion() => new()
		{
			rigidbodyId = 1,
			duration = 2,
			speed = 0.5f,
			phase = 0.25f,
			positions = new[] { Vector3.zero, Vector3.up, new Vector3(0, 1, 1), Vector3.zero, Vector3.zero },
			rotations = new[] { Quaternion.identity, Quaternion.Euler(0, 90, 0), Quaternion.Euler(0, 180, 0), Quaternion.identity, Quaternion.identity }
		};

		private static RigidbodyInstance CreateBody() => new()
		{
			name = "press",
			transform = new LToWorld(Vector3.zero, Quaternion.identity, Vector3.one),
			mass = 100,
			colliders = new List<RigidbodyColliderInstance>
			{
				new() { transform = new LToWorld(Vector3.zero, Quaternion.identity, Vector3.one), primitive = new PrimitiveColliderInstance { type = PrimitiveColliderType.Box, size = Vector3.one } }
			}
		};

		private static StaticHierarchyMeta CreateHierarchy(RigidbodyMotionInstance motion)
			=> new("map", "1", new List<StaticInstance>()) { rigidbodies = new List<RigidbodyInstance> { CreateBody() }, motions = new List<RigidbodyMotionInstance> { motion } };
	}
}
