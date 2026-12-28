using System;
using UnityEngine;

namespace CarX.Modding.Creator.Runtime
{
	/// <summary>Settings of the Motion marker: the clip that moves the Rigidbody on the marker's object.</summary>
	[Serializable]
	public sealed class RigidbodyMotionMarkerSettings
	{
		public const string MarkerHead = "Motion";

		// Animates the marker object's own Transform (position and rotation, empty path); other curves are ignored.
		public AnimationClip clip;

		[Range(10, 120)]
		public int samplesPerSecond = 60;

		[Min(0.01f)]
		public float speed = 1;

		[Range(0, 1)]
		public float phase;
	}
}
