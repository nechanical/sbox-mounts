namespace UnrealEngine2;

public sealed class UeTimedAmbientSound : Component
{
	[Property] public SoundEvent Sample { get; set; }
	[Property] public Vector3 LocalOffset { get; set; }
	[Property] public float Interval { get; set; }
	[Property] public float Variance { get; set; }

	TimeUntil nextSound;
	readonly List<SoundHandle> handles = new();

	void Schedule() => nextSound = Interval > 0f
		? MathF.Max( 0.1f, Interval + Random.Shared.Float( -Variance, Variance ) )
		: float.PositiveInfinity;

	protected override void OnEnabled() => Schedule();

	protected override void OnUpdate()
	{
		handles.RemoveAll( h => h.Finished );
		if ( Interval <= 0f || nextSound > 0 || Sample == null || Application.IsDedicatedServer ) return;
		Schedule();
		if ( GameObject.PlaySound( Sample, LocalOffset ) is { } handle ) handles.Add( handle );
	}

	protected override void OnDisabled()
	{
		foreach ( var handle in handles ) handle.Stop();
		handles.Clear();
	}
}
