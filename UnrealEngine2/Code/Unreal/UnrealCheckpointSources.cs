using System;
using System.Collections.Generic;
using System.Linq;

namespace UnrealEngine2.Unreal;

public sealed record UnrealCheckpointSource( string Objective, string Stage, bool InitialWave );

internal static class UnrealCheckpointSources
{
	static readonly (string Property, string Stage)[] Events =
	[
		("ActivationEvents", "Activation"),
		("DeActivationEvents", "Deactivation"),
		("CompletionEvents", "Completion"),
		("FailureEvents", "Failure")
	];

	public static Dictionary<string, List<UnrealCheckpointSource>> Read( UnrealPackage pkg, IEnumerable<UnrealBrushVolume> volumes,
		IEnumerable<UnrealExport> actors )
	{
		var result = new Dictionary<string, List<UnrealCheckpointSource>>( StringComparer.OrdinalIgnoreCase );
		foreach ( var volume in volumes )
			if ( string.Equals( volume.Role.Type, "KF_StoryCheckPointVolume", StringComparison.OrdinalIgnoreCase ) && !string.IsNullOrEmpty( volume.Actor.Tag ) )
				result.TryAdd( volume.Actor.Tag, new() );
		if ( result.Count == 0 ) return result;

		var initialEvents = ReadMatchStartEvents( pkg, actors );
		foreach ( var export in actors.Where( e => e.ClassName.Equals( "KF_StoryObjective", StringComparison.OrdinalIgnoreCase ) && e.SerialSize > 0 ) )
		{
			try
			{
				var reader = pkg.CreateExportReader( export );
				var properties = pkg.ReadObjectHeader( reader, export );
				string objective = properties.GetString( "ObjectiveName", export.ObjectName );
				bool initialWave = initialEvents.Contains( properties.GetString( "Tag", "" ) ) && IsWholeWaveObjective( pkg, reader, properties );
				foreach ( var (property, stage) in Events )
					foreach ( var eventName in ReadNames( pkg, reader, properties.Find( property ) ) )
						if ( result.TryGetValue( eventName, out var sources ) )
							sources.Add( new( objective, stage, initialWave && stage == "Completion" ) );
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping unreadable story objective {pkg.PackageName}.{export.FullName}: {ex.Message}" );
			}
		}
		return result;
	}

	static bool IsWholeWaveObjective( UnrealPackage pkg, UnrealReader reader, List<UnrealProperty> properties )
	{
		// Only bridge a whole-wave goal the game actually simulates. Item, area, timed and
		// escort conditions require the objective runtime even when a wave is also present.
		if ( properties.Find( "Copy_SuccessConditions_From" ) != null || properties.Find( "Copy_FailureConditions_From" ) != null ) return false;
		if ( UnrealProperties.ReadObjectRefArray( properties.Find( "FailureConditions" ), reader ).Length > 0 ) return false;
		var conditions = UnrealProperties.ReadObjectRefArray( properties.Find( "SuccessConditions" ), reader );
		if ( conditions.Length != 1 || pkg.ResolveRef( conditions[0] ).LocalExport is not { } counter
			|| !counter.ClassName.Equals( "ObjCondition_WaveCounter", StringComparison.OrdinalIgnoreCase ) ) return false;
		var settings = pkg.ReadObjectHeader( pkg.CreateExportReader( counter ), counter );
		return settings.GetBool( "bUseCurrentWave", true ) && settings.GetBool( "bSumOfAllCycles", true );
	}

	static HashSet<string> ReadMatchStartEvents( UnrealPackage pkg, IEnumerable<UnrealExport> actors )
	{
		var events = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "MatchInProgress" };
		foreach ( var export in actors.Where( e => e.ClassName.Equals( "KF_DialogueSpot", StringComparison.OrdinalIgnoreCase ) && e.SerialSize > 0 ) )
		{
			try
			{
				var reader = pkg.CreateExportReader( export );
				var properties = pkg.ReadObjectHeader( reader, export );
				if ( !string.Equals( properties.GetString( "Tag" ), "MatchInProgress", StringComparison.OrdinalIgnoreCase ) ) continue;
				foreach ( var dialogue in UnrealProperties.ReadStructArray( properties.Find( "Dialogues" ), reader, pkg ) )
				{
					var dialogueEvents = dialogue.Find( "Events" )?.StructProperties;
					if ( dialogueEvents == null ) continue;
					string required = dialogueEvents.GetString( "RequiredEvent", "None" );
					if ( !required.Equals( "None", StringComparison.OrdinalIgnoreCase ) && !events.Contains( required ) ) break;
					Add( dialogueEvents.GetString( "DisplayingEvent" ) );
					Add( dialogueEvents.GetString( "DisplayedEvent" ) );
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping unreadable dialogue spot {pkg.PackageName}.{export.FullName}: {ex.Message}" );
			}
		}

		// Some maps put a countdown between the prologue and the opening wave. Follow
		// only event waits and the straight path through timer and HUD-message actions.
		var startupSignals = new HashSet<string>( events, StringComparer.OrdinalIgnoreCase );
		foreach ( var export in actors.Where( e => e.ClassName.Equals( "ScriptedTrigger", StringComparison.OrdinalIgnoreCase ) && e.SerialSize > 0 ) )
		{
			try
			{
				var reader = pkg.CreateExportReader( export );
				var properties = pkg.ReadObjectHeader( reader, export );
				var actions = UnrealProperties.ReadObjectRefArray( properties.Find( "Actions" ), reader );
				if ( actions.Length == 0 || pkg.ResolveRef( actions[0] ).LocalExport is not { } first
					|| !first.ClassName.Equals( "ACTION_WAITFOREVENT", StringComparison.OrdinalIgnoreCase ) ) continue;
				var wait = pkg.ReadObjectHeader( pkg.CreateExportReader( first ), first );
				if ( !startupSignals.Contains( wait.GetString( "ExternalEvent", "" ) ) ) continue;
				foreach ( var index in actions.Skip( 1 ) )
				{
					if ( pkg.ResolveRef( index ).LocalExport is not { } action ) break;
					switch ( action.ClassName.ToUpperInvariant() )
					{
						case "ACTION_WAITFORTIMER":
						case "ACTION_LOCALIZEDMESSAGE":
							continue;
						case "ACTION_TRIGGEREVENT":
							var signal = pkg.ReadObjectHeader( pkg.CreateExportReader( action ), action );
							Add( signal.GetString( "Event" ) );
							continue;
					}
					break;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping unreadable scripted trigger {pkg.PackageName}.{export.FullName}: {ex.Message}" );
			}
		}
		return events;

		void Add( string eventName )
		{
			if ( !string.IsNullOrEmpty( eventName ) && !eventName.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) events.Add( eventName );
		}
	}

	static IEnumerable<string> ReadNames( UnrealPackage pkg, UnrealReader source, UnrealProperty property )
	{
		if ( property is not { Type: UnrealPropertyType.Array, RawSize: > 0 } ) yield break;
		var reader = new UnrealReader( source.Buffer, property.RawOffset, property.RawSize );
		int count = reader.ReadCheckedCount( 1, 10000 );
		for ( int i = 0; i < count; i++ ) yield return pkg.GetName( reader.ReadCompactIndex() );
	}
}
