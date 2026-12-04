namespace UnrealEngine2;

public sealed class UeAmbientSoundSample
{
	public SoundEvent Sample { get; set; }
	public double Weight { get; set; }
}

public sealed class UeLoopingAmbientSound : Component
{
	[Property] public List<UeAmbientSoundSample> Samples { get; set; } = new();
	[Property] public Vector3 LocalOffset { get; set; }

	SoundHandle handle;

	internal SoundEvent SelectSample( double fraction )
	{
		static bool IsPlayable( UeAmbientSoundSample entry ) => entry is { Sample: not null, Weight: > 0d } && double.IsFinite( entry.Weight );
		double remaining = fraction * Samples.Sum( entry => IsPlayable( entry ) ? entry.Weight : 0d );
		SoundEvent last = null;
		foreach ( var entry in Samples )
		{
			if ( !IsPlayable( entry ) ) continue;
			last = entry.Sample;
			remaining -= entry.Weight;
			if ( remaining < 0d ) return last;
		}
		return last;
	}

	protected override void OnEnabled()
	{
		if ( !Application.IsDedicatedServer && SelectSample( Random.Shared.NextDouble() ) is { } sample )
			handle = GameObject.PlaySound( sample, LocalOffset );
	}

	protected override void OnDisabled()
	{
		handle?.Stop();
		handle = null;
	}
}
