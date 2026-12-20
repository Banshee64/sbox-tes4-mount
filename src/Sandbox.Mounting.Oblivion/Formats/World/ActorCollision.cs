using System;
using System.Collections.Generic;

namespace Oblivion.Formats.World;

using Vector3 = System.Numerics.Vector3;

/// <summary>
/// An actor's character controller shape, as the game builds it (bhkCharacterController's constructor, from
/// MobileObject::InitHavok): characters get the default box (23 × 17.5 × 64 half extents); creatures the skeleton's
/// BSBound box times their scale, or 25 × scale with the model's bound radius where there's none. A box taller than it is
/// wide gives one upright capsule of radius (x + y) / 2; a lower one makes the actor a quadruped: a capsule lying along the
/// longer horizontal axis with the smaller other extent as radius, raised on two leg capsules when there's room.
/// Game units, in the actor's own frame (z up, standing on z = 0, facing +Y).
/// </summary>
public sealed class ActorCollision
{
	public readonly record struct Capsule( Vector3 A, Vector3 B, float Radius );

	public List<Capsule> Capsules { get; } = new();
	/// <summary>The controller's radius: how close it keeps to walls (the agent's radius).</summary>
	public float Radius { get; private set; }
	/// <summary>
	/// Twice the box's half height, for every actor. A deliberate departure: for a quadruped bhkCharacterController's
	/// constructor sets its height (fHeight) to twice the longer horizontal extent, the length of the lying capsule; the
	/// box's height is kept here because it is what the navigation agent needs.
	/// </summary>
	public float Height { get; private set; }
	public bool Quadruped { get; private set; }

	public static readonly Vector3 DefaultExtents = new( 23f, 17.5f, 64f );

	/// <param name="bound">The skeleton's BSBound (centre, half extents), or null.</param>
	/// <param name="boundRadius">The model's bounding sphere radius, used when there's no BSBound.</param>
	public static ActorCollision Build( (Vector3 Center, Vector3 Extents)? bound, float scale, float boundRadius, bool defaultShape )
	{
		Vector3 ext, center = Vector3.Zero;
		bool quadruped = false;
		if ( defaultShape )
			ext = DefaultExtents;
		else if ( bound is { } b )
		{
			ext = b.Extents * scale;
			center = b.Center * scale;
		}
		else
		{
			float size = scale * 25f;
			ext = new Vector3( size, size, boundRadius ); // (not yet a quadruped, so the radius goes up)
		}
		if ( ext.Z < ext.X || ext.Z < ext.Y ) quadruped = true;

		var result = new ActorCollision { Quadruped = quadruped, Height = ext.Z * 2 };
		Vector3 top = center, bottom = default;
		float radius;
		if ( quadruped )
		{
			top.Z = 0;
			float max;
			bool alongX = ext.X > ext.Y;
			if ( alongX )
			{
				(radius, max) = ext.Y < ext.Z ? (ext.Y, ext.Z) : (ext.Z, ext.Y);
				bottom.Y = top.Y;
				top.X = ext.X - radius + top.X;
				bottom.X = -top.X;
			}
			else
			{
				(radius, max) = ext.X < ext.Z ? (ext.X, ext.Z) : (ext.Z, ext.X);
				bottom.X = top.X;
				top.Y = ext.Y - radius + top.Y;
				bottom.Y = -top.Y;
			}
			if ( max * 0.75f > radius )
			{
				// a lying capsule raised by the spare height, on two short leg capsules, one at each end
				max -= radius;
				top.Z = bottom.Z = max * 2 + radius;
				result.Capsules.Add( new Capsule( top, bottom, radius ) );
				result.Capsules.Add( new Capsule( new Vector3( top.X, top.Y - 8, max + 1 ), new Vector3( top.X, top.Y - 8, max - 1 ), max - 1 ) );
				result.Capsules.Add( new Capsule( new Vector3( bottom.X, bottom.Y + 8, max + 1 ), new Vector3( bottom.X, bottom.Y + 8, max - 1 ), max - 1 ) );
			}
			else
			{
				// too flat for legs: one capsule on the ground, lifted by its radius so it rests on z = 0
				bottom.Z = 0;
				result.Capsules.Add( new Capsule( top + new Vector3( 0, 0, radius ), bottom + new Vector3( 0, 0, radius ), radius ) );
			}
		}
		else
		{
			// one upright capsule the box's height, standing on the ground
			radius = (ext.X + ext.Y) * 0.5f;
			float half = Math.Max( ext.Z - radius, 0 );
			result.Capsules.Add( new Capsule( new Vector3( center.X, center.Y, radius ), new Vector3( center.X, center.Y, radius + half * 2 ), radius ) );
		}
		result.Radius = radius;
		return result;
	}
}
