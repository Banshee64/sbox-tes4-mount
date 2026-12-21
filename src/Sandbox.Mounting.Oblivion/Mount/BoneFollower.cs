namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// Keeps its object on one bone of a body each frame, once the body's animation (or ragdoll) has posed it: the scene
/// poses bones at UpdateBones, order 0, after every OnUpdate, so this runs just after that. On its own component, so a
/// weapon keeps following its owner's ragdoll after the owner's brain is gone.
/// </summary>
[Hide]
sealed class OblivionBoneFollower : Component
{
	public SkinnedModelRenderer Body { get; set; }
	public string Bone { get; set; }
	System.IDisposable _hook;

	protected override void OnEnabled() =>
		_hook = Scene.AddHook( GameObjectSystem.Stage.UpdateBones, 100, Follow, nameof( OblivionBoneFollower ), "object on its bone" );

	protected override void OnDisabled()
	{
		_hook?.Dispose();
		_hook = null;
	}

	void Follow()
	{
		if ( !this.IsValid() || !Body.IsValid() || Bone is null ) return;
		if ( Body.TryGetBoneTransform( Bone, out var transform ) )
			WorldTransform = transform.WithScale( 1 );
	}
}
