namespace UnrealEngine2;

public sealed class UeCheckpointObjectiveSource
{
	public string Objective { get; set; }
	public string Stage { get; set; }
	public bool InitialWave { get; set; }
}

public sealed class UeStoryCheckpoint : UeMapActor, Component.ITriggerListener
{
	[Property] public List<string> PlayerStarts { get; set; } = new();
	[Property] public bool ActivateOnTouch { get; set; } = true;
	[Property] public bool StoryMode { get; set; } = true;
	[Property] public bool StartsEnabled { get; set; }
	[Property] public bool SingleActivation { get; set; } = true;
	[Property] public string Map { get; set; }
	[Property] public List<UeCheckpointObjectiveSource> ObjectiveSources { get; set; } = new();
	bool activated;

	public void OnTriggerEnter( Collider other )
	{
		if ( !ActivateOnTouch ) return;
		for ( var go = other?.GameObject; go != null; go = go.Parent )
		{
			if ( !go.Tags.Has( "player" ) ) continue;
			Activate();
			break;
		}
	}

	public void Trigger()
	{
		if ( !ActivateOnTouch ) Activate();
	}

	public void SignalObjective( string objective, string stage )
	{
		if ( ObjectiveSources.Any( source => string.Equals( source.Objective, objective, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( source.Stage, stage, StringComparison.OrdinalIgnoreCase ) ) ) Trigger();
	}

	public void SignalInitialWaveCleared()
	{
		if ( ObjectiveSources.Any( source => source.InitialWave ) ) Trigger();
	}

	public void RestoreInitialState() => activated = false;

	public void Activate()
	{
		if ( !StoryMode || (activated && SingleActivation) || PlayerStarts.Count == 0 ) return;
		activated = true;
		var active = PlayerStarts.ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var start in Scene.GetAllComponents<UePlayerStart>() )
			if ( start.Map == Map ) start.SetAvailable( active.Contains( start.GameObject.Name ) );
	}
}
