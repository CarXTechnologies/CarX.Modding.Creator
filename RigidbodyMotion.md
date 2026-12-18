# Rigidbody motion

A Rigidbody can follow a looping animation clip in the game: a press, a pusher, a moving platform.

1. In MapUploader, put the Rigidbody and its colliders on the object that moves, and add `GameMarkerData` with the `Motion` marker to that same object.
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
| `positions`, `rotations` | World poses of the body at `k * duration / (count - 1)`, 2–72000 samples. |

The motion lives outside `RigidbodyInstance` on purpose: room replication hashes the Rigidbody definitions, and a field there would change that digest for every map. JsonUtility writes an empty entry for an absent motion, so an entry without samples means no motion.

The parent of a moving Rigidbody must not move: the poses are sampled in the parent's space and stored in world space. A moving Rigidbody cannot be inside another Rigidbody; it may be the root of a baked vertex animation.

## Playback

The client evaluates the pose of the current time (linear between samples, normalized lerp for rotation) and, on every physics step, sets the body velocity that brings it there. A dynamic body keeps its mass, ignores gravity and sleep, and pushes whatever it hits; a kinematic body moves like a platform that cannot be stopped. Constraints do not apply to moving bodies.

The time is shared: in an online room it comes from the server clock, so all players see the same phase; offline it counts from the map load. Moving bodies are not replicated over the network.
