using Oblivion.Formats.Nif;
using Oblivion.Tests.Support;
using Xunit.Abstractions;

namespace Oblivion.Tests.Tier2;

public class RagdollTests( ITestOutputHelper output )
{
	static readonly string[] Skeletons =
	[
		@"meshes\characters\_male\skeleton.nif", @"meshes\characters\_male\skeletonbeast.nif",
		@"meshes\creatures\rat\skeleton.nif", @"meshes\creatures\wolf\skeleton.nif", @"meshes\creatures\horse\skeleton.nif",
		@"meshes\creatures\minotaur\skeleton.nif", @"meshes\creatures\skeleton\skeleton.nif",
	];

	/// <summary>Every constraint's two pivots, each in its own body's space, meet at the bind pose, and a limited hinge's
	/// zero-angle axes agree there.</summary>
	[SkippableFact]
	public void SkeletonRagdollPivotsMeetAtTheBindPose()
	{
		OblivionData.Require();
		foreach ( var path in Skeletons )
		{
			if ( !OblivionData.Archives.TryGet( path, out var file ) ) { output.WriteLine( $"{path}: not found" ); continue; }
			var nif = NifFile.Read( OblivionData.Archives.Read( file.Path ) );
			var ragdoll = NifModel.Ragdoll( nif );
			var bones = NifModel.NamedNodeWorlds( nif );
			var offsets = ragdoll.Bodies.ToDictionary( b => b.Bone, b => b.Offset );
			float worst = 0, worstAxis = 1, worstPlane = 1;
			foreach ( var joint in ragdoll.Joints )
			{
				var a = bones[joint.BoneA] * offsets[joint.BoneA];
				var b = bones[joint.BoneB] * offsets[joint.BoneB];
				var c = joint.Constraint;
				var pa = a.Point( c.PivotA * NifModel.HavokScale );
				var pb = b.Point( c.PivotB * NifModel.HavokScale );
				worst = Math.Max( worst, System.Numerics.Vector3.Distance( pa, pb ) );
				var axisA = System.Numerics.Vector3.Normalize( a.Direction( c.AxisA ) );
				var axisB = System.Numerics.Vector3.Normalize( b.Direction( c.AxisB ) );
				var planeA = System.Numerics.Vector3.Normalize( a.Direction( c.PlaneA ) );
				var planeB = System.Numerics.Vector3.Normalize( b.Direction( c.PlaneB ) );
				worstAxis = Math.Min( worstAxis, System.Numerics.Vector3.Dot( axisA, axisB ) );
				worstPlane = Math.Min( worstPlane, System.Numerics.Vector3.Dot( planeA, planeB ) );
				if ( path.Contains( "_male\\skeleton.nif" ) )
					output.WriteLine( $"   {c.Type,-26} {(c.Hinge ? "hinge" : "ragdoll")} {joint.BoneA} -> {joint.BoneB}: gap {System.Numerics.Vector3.Distance( pa, pb ):F2}, axis·axis {System.Numerics.Vector3.Dot( axisA, axisB ):F2}, plane·plane {System.Numerics.Vector3.Dot( planeA, planeB ):F2}, cone {c.ConeMax * 57.3f:F0} plane {c.PlaneMin * 57.3f:F0}..{c.PlaneMax * 57.3f:F0} twist {c.TwistMin * 57.3f:F0}..{c.TwistMax * 57.3f:F0}" );
			}
			// a limited hinge's zero-angle axis: A's first perpendicular, and on B its stored perpendicular crossed with the axle
			foreach ( var joint in ragdoll.Joints.Where( j => j.Constraint.Hinge ) )
			{
				var c = joint.Constraint;
				var a1 = System.Numerics.Vector3.Normalize( (bones[joint.BoneA] * offsets[joint.BoneA]).Direction( c.PlaneA ) );
				var b1 = System.Numerics.Vector3.Normalize( (bones[joint.BoneB] * offsets[joint.BoneB]).Direction( System.Numerics.Vector3.Cross( c.PlaneB, c.AxisB ) ) );
				Assert.True( System.Numerics.Vector3.Dot( a1, b1 ) > 0.9f, $"{path}: hinge {joint.BoneA} zero axes disagree" );
			}
			var shapes = ragdoll.Bodies.Sum( b => b.Shapes.Capsules.Count + b.Shapes.Spheres.Count + b.Shapes.Boxes.Count + b.Shapes.Hulls.Count + b.Shapes.Meshes.Count );
			output.WriteLine( $"{path}: {ragdoll.Bodies.Count} bodies ({shapes} shapes, mass {ragdoll.Bodies.Sum( b => b.Mass ):F0}), {ragdoll.Joints.Count} joints; worst pivot gap {worst:F2} units, worst axis agreement {worstAxis:F2}, plane {worstPlane:F2}" );
			Assert.True( ragdoll.Bodies.Count > 1 );
			Assert.True( worst < 2f, $"{path}: pivots {worst} apart" );
		}
	}
}
