using Sandbox.ModelEditor;

namespace UnrealEngine2;

[GameData( "ue2_anim_events" )]
public sealed class UeAnimEventsData
{
	public List<UeAnimSequenceInfo> Sequences { get; set; } = new();

	public IReadOnlyList<UeAnimEvent> GetEvents( string sequenceName )
		=> Sequences.Find( s => string.Equals( s.Name, sequenceName, StringComparison.OrdinalIgnoreCase ) )?.Events
			?? Array.Empty<UeAnimEvent>();
}

public sealed class UeAnimSequenceInfo
{
	public string Name { get; set; }
	public string SourceAnimation { get; set; }
	public int NumFrames { get; set; }
	public float FramesPerSecond { get; set; }
	public UeAnimEvent[] Events { get; set; } = Array.Empty<UeAnimEvent>();
}

public sealed class UeAnimEvent
{
	public float NormalizedTime { get; set; }
	public float Frame { get; set; }
	public float TimeSeconds { get; set; }
	public string FunctionName { get; set; }
	public string NotifyClass { get; set; }
	public string NotifyName { get; set; }
	public string SoundObject { get; set; }
	/// <summary>Mounted samples in authored order. A UE2 SoundGroup can reference multiple samples.</summary>
	public string[] SoundPaths { get; set; } = Array.Empty<string>();
	public float Volume { get; set; } = 1;
	/// <summary>Authored sound radius in Unreal units.</summary>
	public float Radius { get; set; }
	public bool RandomPitch { get; set; }
	public string EffectClass { get; set; }
	public string EffectTag { get; set; }
	public float DrawScale { get; set; } = 1f;
	public Vector3 DrawScale3D { get; set; } = Vector3.One;
	public string Bone { get; set; }
	/// <summary>Bone-local effect offset converted to s&amp;box coordinates and units.</summary>
	public Vector3 OffsetLocation { get; set; }
	public Rotation OffsetRotation { get; set; } = Rotation.Identity;
	public bool Attach { get; set; }
	public string DestroyTag { get; set; }
	public bool ExpireParticles { get; set; }
}
