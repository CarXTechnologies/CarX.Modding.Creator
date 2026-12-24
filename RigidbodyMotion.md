# Rigidbody motion

A Rigidbody can follow a looping animation clip in the game: a press, a pusher, a moving platform.

1. In MapUploader, put the Rigidbody and its colliders on the object that moves, and add `GameMarkerData` with the `Motion` marker to that same object. Without an enabled collider the body is not exported, and the export stops with an error.
2. Assign a generic animation clip that animates the object's own Transform: `m_LocalPosition` and `m_LocalRotation` (or Euler angles) with an empty path. Curves of child objects, scale, other components and object references are ignored.
3. Set the bake rate (10–120 samples per second of clip time), playback speed and start phase. The clip always loops; make its last pose match the first one, or the body jumps when the cycle restarts.
4. Export as `Binary` or `Wavefront`. Rebuild both MapUploader and the client with the updated Creator module. Older clients load the map and keep the body still at its authored pose.

## Format

`hierarchies/<scene>.json` (`StaticHierarchyMeta`) gets `motions`, a list of `RigidbodyMotionInstance`:

| Field | Meaning |
| --- | --- |
| `rigidbodyId` | One-based index into `rigidbodies`. |
| `duration` | Length of one cycle in clip time, seconds (at most 600). |
| `speed` | Playback rate; a cycle lasts `duration / speed` seconds (more than 0, at most 100). |
| `phase` | Start offset as a fraction of the cycle (0–1). |
| `positions`, `rotations` | World poses of the body at `k * duration / (count - 1)`, 2–72001 samples, at most 1000000 in all motions of a map. |

The motion lives outside `RigidbodyInstance` on purpose: room replication hashes the Rigidbody definitions, and a field there would change that digest for every map. A map without motion has an empty list; an entry without samples is invalid.

The parent of a moving Rigidbody must not move: the poses are sampled in the parent's space and stored in world space. A moving Rigidbody cannot be inside another Rigidbody; it may be the root of a baked vertex animation.

## Playback

The client evaluates the pose of the current time (linear between samples, normalized lerp for rotation) and, on every physics step, sets the body velocity that brings it there. A dynamic body keeps its mass, ignores gravity and sleep, and pushes whatever it hits; a kinematic body moves like a platform that cannot be stopped. Constraints do not apply to moving bodies.

The time is shared: in an online room it comes from the server clock, so all players see the same phase; offline it goes on with the physics time, also after leaving a room. When the clock jumps, or a clip whose ends differ starts its cycle again, the body is moved to its new pose without speed instead of being driven there. Moving bodies are not replicated over the network.
