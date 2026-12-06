using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	// Keep array order, including unknown actions. Their index is a valid GotoAction target.
	string ReadSequenceActions( UnrealPackage map, UnrealMapActor actor, Dictionary<string, List<UVec3>> targets )
	{
		var list = new List<UeScriptAction>();
		var property = actor.Properties.Find( "Actions" );
		if ( property == null ) return "[]";
		var owner = property.SourcePackage ?? map;
		var reader = owner.CreateExportReader( property.SourceExport ?? actor.Export );
		try
		{
			foreach ( var index in UnrealProperties.ReadObjectRefArray( property, reader ) )
			{
				var item = new UeScriptAction();
				list.Add( item );
				if ( !Host.TryResolveObject( owner, owner.ResolveRef( index ), ".u", out var package, out var action ) ) continue;
				var cls = package.ResolveRef( action.ClassIndex );
				item.Kind = (cls.PackageName + "." + cls.ObjectName).ToLowerInvariant();
				var props = package.ReadObjectHeader( package.CreateExportReader( action ), action );
				if ( !IsBuiltInAction( item.Kind ) )
				{
					var inherited = InheritedBuiltIn( package, cls, props );
					if ( inherited != null ) { item.Kind = inherited; item.ValidForTrigger = props.GetBool( "bValidForTrigger", true ); }
					else { item.Source = package.RelativePath; item.Export = action.Index + 1; }
				}
				item.Tag = props.GetString( "ExternalEvent" ) ?? props.GetString( "Event" ) ?? props.GetString( "DestinationTag" )
					?? props.GetString( "ViewTargetTag" ) ?? props.GetString( "TriggeredConditionTag" ) ?? props.GetString( "NextScriptTag" ) ?? "";
				item.Name = props.GetString( "BaseAnim" ) ?? props.GetString( "Message" ) ?? "";
				item.Number = item.Kind switch
				{
					"gameplay.action_waitfortimer" => props.GetFloat( "PauseTime" ),
					"gameplay.action_waitforanimend" => props.GetInt( "Channel" ),
					"gameplay.action_gotoaction" => props.GetInt( "ActionNumber" ),
					"gameplay.action_ifrandompct" => props.GetFloat( "Probability" ),
					"gameplay.action_waitforplayer" => props.GetFloat( "Distance", 150 ) * UnrealMath.UnitScale,
					_ => 0
				};
				if ( item.Kind == "gameplay.action_playsound" )
				{
					var sound = props.Find( "Sound" );
					var soundPackage = sound?.SourcePackage ?? package;
					item.Name = Host.GetNotifySoundPaths( soundPackage, soundPackage.ResolveRef( sound?.IntValue ?? 0 ) ).FirstOrDefault() ?? "";
					item.Number = props.GetFloat( "Volume", 1 );
					item.Rate = props.GetFloat( "Pitch", 1 );
					item.Flag = props.GetBool( "bAttenuate", true );
				}
				else
				{
					item.Rate = props.GetFloat( "AnimRate", 1 );
					item.Flag = props.GetBool( "bLoopAnim" );
					item.Iterations = props.GetInt( "AnimIterations" );
				}
				if ( targets.TryGetValue( item.Tag, out var points ) && points.Count != 0 )
					item.Point = UnrealMath.ToPosition( points[0] );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"Could not read {map.PackageName}.{actor.Name} actions: {e.Message}" );
			list.Add( new UeScriptAction() );
		}
		return Sandbox.Json.Serialize( list );
	}

	// A data-only subclass can reuse a stock action, including its class defaults. As soon as a
	// subclass changes executable behavior, resolve the entire action through its virtual methods.
	string InheritedBuiltIn( UnrealPackage owner, UnrealObjectRef type, List<UnrealProperty> placed )
	{
		var chain = new List<(UnrealPackage Package, UnrealExport Class)>();
		for ( int depth = 0; depth < 64 && Host.TryResolveObject( owner, type, ".u", out owner, out var cls, "Class" ); depth++ )
		{
			string name = (owner.PackageName + "." + cls.ObjectName).ToLowerInvariant();
			chain.Add( (owner, cls) );
			if ( IsBuiltInAction( name ) )
			{
				foreach ( var (p, c) in chain ) placed.AddRange( UnrealActorClass.ReadDefaults( p, c, out _ ) );
				return name;
			}
			if ( name == "gameplay.scriptedaction" || owner.Exports.Any( e => e.PackageIndex == cls.Index + 1 && e.ClassName == "Function"
				&& !e.ObjectName.Equals( "GetActionString", StringComparison.OrdinalIgnoreCase ) ) ) break;
			type = owner.ResolveRef( cls.SuperIndex );
		}
		return null;
	}

	static bool IsBuiltInAction( string name ) => name is
		"gameplay.action_waitforevent" or "gameplay.action_waitfortimer" or "gameplay.action_triggerevent"
		or "gameplay.action_gotoaction" or "gameplay.action_endsection" or "gameplay.action_ifrandompct" or "gameplay.action_ifcondition"
		or "gameplay.action_playsound" or "gameplay.action_leavesequence" or "gameplay.action_changescript" or "gameplay.action_setviewtarget"
		or "gameplay.action_walk" or "gameplay.action_run" or "gameplay.action_waitforplayer" or "gameplay.action_movetopoint"
		or "gameplay.action_movetoplayer" or "gameplay.action_playanim" or "kfmod.action_playkfreplicatedanim" or "gameplay.action_waitforanimend";

	sealed class UeScriptAction
	{
		public string Source { get; set; }
		public int Export { get; set; }
		public bool? ValidForTrigger { get; set; }
		public string Kind { get; set; } = "None";
		public string Tag { get; set; }
		public string Name { get; set; }
		public Vector3? Point { get; set; }
		public float Number { get; set; }
		public float Rate { get; set; }
		public bool Flag { get; set; }
		public int Iterations { get; set; }
	}
}
