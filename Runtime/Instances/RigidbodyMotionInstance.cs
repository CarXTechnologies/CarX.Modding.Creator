using System;
using System.IO;
using UnityEngine;

namespace CarX.Modding.Creator.Runtime
{
	/// <summary>
	/// Looping keyframed motion of one exported Rigidbody: world poses of the body sampled evenly over one clip cycle.
	/// The client drives the body towards the pose of the current time on every physics step, so a dynamic body
	/// keeps its mass and pushes what it hits, and a kinematic body moves like a platform.
	/// </summary>
	/// <remarks>
	/// Kept out of <see cref="RigidbodyInstance"/> on purpose: the room replication digest hashes Rigidbody
	/// definitions, and a new field there would change it for every map, not only for maps with motion.
	/// Older clients skip <see cref="StaticHierarchyMeta.motions"/> and keep the body at its authored pose.
	/// </remarks>
	[Serializable]
	public sealed class RigidbodyMotionInstance
	{
		public const int MinSampleCount = 2;
		// MaxDuration at the highest bake rate, 120 samples per second, and the last sample of the cycle.
		public const int MaxSampleCount = 72001;
		/// <summary>Samples of all motions of one map; 28 bytes each in memory. The client rejects a map with more.</summary>
		public const int MaxTotalSampleCount = 1000000;
		public const float MaxDuration = 600f;
		public const float MaxSpeed = 100f;
		// Largest difference between the first and the last pose of a clip that loops without a jump: meters and degrees.
		public const float LoopPositionTolerance = 0.01f;
		public const float LoopAngleTolerance = 0.5f;

		// One-based index into StaticHierarchyMeta.rigidbodies.
		public int rigidbodyId;
		// Length of one cycle in clip time, seconds.
		public float duration;
		// Playback rate: a cycle lasts duration / speed seconds.
		public float speed = 1;
		// Start offset as a fraction of the cycle.
		public float phase;
		// World poses of the body at k * duration / (count - 1); the last sample is the end of the cycle.
		public Vector3[] positions;
		public Quaternion[] rotations;

		/// <summary>The last pose matches the first one: the cycle restarts without a jump.</summary>
		public bool isLoopClosed => Vector3.Distance(positions[0], positions[^1]) <= LoopPositionTolerance &&
			Quaternion.Angle(rotations[0], rotations[^1]) <= LoopAngleTolerance;

		/// <summary>Clip time of the cycle at <paramref name="seconds"/> of the shared clock.</summary>
		public static double GetClipTime(double seconds, float duration, float speed, float phase)
		{
			double time = seconds * speed + (double)phase * duration;
			time %= duration;
			return time < 0 ? time + duration : time;
		}

		/// <summary>Pose at <paramref name="clipTime"/>: linear between samples, normalized lerp for rotation.</summary>
		public static void Evaluate(Vector3[] positions, Quaternion[] rotations, float duration, double clipTime,
			out Vector3 position, out Quaternion rotation)
		{
			int last = positions.Length - 1;
			double sample = Math.Clamp(clipTime / duration, 0, 1) * last;
			int index = Math.Min((int)sample, last - 1);
			float t = (float)(sample - index);
			position = Vector3.LerpUnclamped(positions[index], positions[index + 1], t);
			Quaternion from = rotations[index];
			Quaternion to = rotations[index + 1];
			if (Quaternion.Dot(from, to) < 0)
			{
				to = new Quaternion(-to.x, -to.y, -to.z, -to.w);
			}

			rotation = Quaternion.LerpUnclamped(from, to, t).normalized;
		}

		public void Evaluate(double seconds, out Vector3 position, out Quaternion rotation)
			=> Evaluate(positions, rotations, duration, GetClipTime(seconds, duration, speed, phase), out position, out rotation);

		/// <summary>Rejects data the client cannot play; <paramref name="bodyCount"/> is the hierarchy's Rigidbody count.</summary>
		public void Validate(int bodyCount)
		{
			if (rigidbodyId < 1 || rigidbodyId > bodyCount)
			{
				throw new InvalidDataException("Rigidbody motion refers to a missing Rigidbody.");
			}

			if (!float.IsFinite(duration) || duration <= 0 || duration > MaxDuration ||
				!float.IsFinite(speed) || speed <= 0 || speed > MaxSpeed ||
				!float.IsFinite(phase) || phase < 0 || phase > 1)
			{
				throw new InvalidDataException("Invalid Rigidbody motion timing.");
			}

			if (positions == null || rotations == null || positions.Length != rotations.Length ||
				positions.Length < MinSampleCount || positions.Length > MaxSampleCount)
			{
				throw new InvalidDataException("Invalid Rigidbody motion sample count.");
			}

			for (int i = 0; i < positions.Length; i++)
			{
				Vector3 p = positions[i];
				Quaternion q = rotations[i];
				if (!float.IsFinite(p.x) || !float.IsFinite(p.y) || !float.IsFinite(p.z) ||
					!float.IsFinite(q.x) || !float.IsFinite(q.y) || !float.IsFinite(q.z) || !float.IsFinite(q.w) ||
					Math.Abs(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w - 1) > 0.01f)
				{
					throw new InvalidDataException("Invalid Rigidbody motion pose.");
				}
			}
		}
	}
}
