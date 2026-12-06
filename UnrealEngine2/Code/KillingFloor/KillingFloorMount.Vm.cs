using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NumVec3 = System.Numerics.Vector3;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	/// <summary>
	/// Creates a sandboxed, server-side UE2 (KF1 v128) UnrealScript VM session for mutators and map scripting.
	/// Plain-BCL boundary:
	///   input:  (netMode, onHostEvent(eventName, actorName, args) => response)
	///   output: dispatch(command, args) => result
	/// </summary>
	public Func<int, Func<string, string, string[], string>, Func<string, string[], string>> WorkshopCreateScriptVm
		=> CreateScriptVmSession;

	UeScriptPackageLoader CreateVmLoader() => new( ( requester, reference, out owner, out export ) =>
		TryResolveObject( requester, reference, ".u", out owner, out export, "Class" ) );

	Func<string, string[], string> CreateScriptVmSession( int netMode, Func<string, string, string[], string> onHostEvent )
	{
		EnsureWorkshopPackages();
		var loader = CreateVmLoader();
		var vm = new UeScriptVm( loader, netMode );
		var byName = new Dictionary<string, UeObject>( StringComparer.OrdinalIgnoreCase )
		{
			[vm.Level.Name] = vm.Level,
			[vm.Game.Name] = vm.Game
		};
		var pawns = new Dictionary<string, UeObject>( StringComparer.OrdinalIgnoreCase );

		vm.OnActorSpawned = actor => byName[actor.Name] = actor;
		vm.OnActorDestroyed = actor => byName.Remove( actor.Name );
		vm.OnHostCall = ( name, target, args ) =>
		{
			if ( onHostEvent == null ) return UeValue.Null;
			var strArgs = args.Select( a => a.Value.AsString() ).ToArray();
			string res = onHostEvent( name, target?.Name ?? "", strArgs );
			if ( string.IsNullOrEmpty( res ) ) return UeValue.Null;
			if ( float.TryParse( res, NumberStyles.Float, CultureInfo.InvariantCulture, out float f ) )
				return UeValue.FromFloat( f );
			return UeValue.FromString( res );
		};

		UeObject GetOrCreatePawn( string id )
		{
			if ( string.IsNullOrEmpty( id ) ) return null;
			if ( pawns.TryGetValue( id, out var existing ) && !existing.Destroyed ) return existing;
			var pawnCls = loader.FindClass( "KFMod.KFHumanPawn" ) ?? loader.FindClass( "Engine.Pawn" );
			var pawn = vm.CreateObject( pawnCls, id );
			pawn.SetField( "Level", UeValue.FromObject( vm.Level ) );
			pawns[id] = pawn;
			byName[pawn.Name] = pawn;
			vm.Actors.Add( pawn );
			return pawn;
		}

		return ( command, args ) =>
		{
			args ??= [];
			string Arg( int i, string fallback = "" ) => i < args.Length && args[i] != null ? args[i] : fallback;
			float FloatArg( int i, float fallback = 0f ) => float.TryParse( Arg( i ), NumberStyles.Float, CultureInfo.InvariantCulture, out var v ) ? v : fallback;
			int IntArg( int i, int fallback = 0 ) => int.TryParse( Arg( i ), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v ) ? v : fallback;

			switch ( command.ToLowerInvariant() )
			{
				case "add_mutator":
				{
					var mut = vm.AddMutator( Arg( 0 ) );
					return mut?.Name ?? "";
				}
				case "spawn_actor":
				{
					string clsName = Arg( 0 );
					string tag = Arg( 1 );
					NumVec3? loc = args.Length >= 5 ? new NumVec3( FloatArg( 2 ), FloatArg( 3 ), FloatArg( 4 ) ) : null;
					var actor = vm.SpawnActor( clsName, tag: string.IsNullOrEmpty( tag ) ? null : tag, location: loc );
					return actor?.Name ?? "";
				}
				case "spawn_map_actor":
				{
					var pkg = IndexedPackage( Arg( 0 ) );
					int exportIdx = IntArg( 1 );
					var placed = pkg?.ResolveRef( exportIdx ).LocalExport;
					if ( placed == null ) return "";
					var clsRef = pkg.ResolveRef( placed.ClassIndex );
					var cls = loader.ResolveClass( pkg, clsRef );
					if ( cls == null ) return "";
					var actor = vm.SpawnActor( cls, runLifecycle: false );
					if ( actor == null ) return "";
					actor.Name = placed.ObjectName;
					byName[actor.Name] = actor;
					var cooked = pkg.ReadObjectHeader( pkg.CreateExportReader( placed ), placed );
					loader.ApplyUnrealProperties( actor.Fields, cls.PropertyTemplates, cooked, pkg );
					vm.Call( actor, "PreBeginPlay", [] );
					if ( !actor.Destroyed ) vm.Call( actor, "PostBeginPlay", [] );
					if ( !actor.Destroyed && cls.FindAutoState() is { } autoSt )
						vm.GotoState( actor, autoSt.Name, "Begin" );
					return actor.Destroyed ? "" : actor.Name;
				}
				case "step":
				{
					vm.Step( FloatArg( 0 ) );
					return vm.TimeSeconds.ToString( "R", CultureInfo.InvariantCulture );
				}
				case "trigger":
				{
					vm.TriggerEvent( Arg( 0 ), byName.GetValueOrDefault( Arg( 1 ) ), byName.GetValueOrDefault( Arg( 2 ) ) );
					return "ok";
				}
				case "untrigger":
				{
					vm.UnTriggerEvent( Arg( 0 ), byName.GetValueOrDefault( Arg( 1 ) ), byName.GetValueOrDefault( Arg( 2 ) ) );
					return "ok";
				}
				case "modify_player":
				{
					var pawn = GetOrCreatePawn( Arg( 0, "Player0" ) );
					int before = vm.GrantedWeapons.Count;
					vm.RunModifyPlayer( pawn );
					var granted = vm.GrantedWeapons.Skip( before ).Select( g => g.WeaponClass );
					return string.Join( ",", granted );
				}
				case "mutate":
				{
					var sender = GetOrCreatePawn( Arg( 1 ) );
					vm.RunMutate( Arg( 0 ), sender );
					return "ok";
				}
				case "score_kill":
				{
					vm.RunScoreKill( GetOrCreatePawn( Arg( 0 ) ), GetOrCreatePawn( Arg( 1 ) ) );
					return "ok";
				}
				case "net_damage":
				{
					int orig = IntArg( 0 );
					int dmg = IntArg( 1 );
					var injured = GetOrCreatePawn( Arg( 2 ) );
					var instigator = GetOrCreatePawn( Arg( 3 ) );
					var dmgCls = loader.FindClass( Arg( 4 ) );
					int result = vm.RunNetDamage( orig, dmg, injured, instigator, NumVec3.Zero, NumVec3.Zero, dmgCls );
					return result.ToString( CultureInfo.InvariantCulture );
				}
				case "get_field":
				{
					return byName.TryGetValue( Arg( 0 ), out var obj ) ? obj.GetField( Arg( 1 ) ).AsString() : "";
				}
				case "set_field":
				{
					if ( !byName.TryGetValue( Arg( 0 ), out var obj ) ) return "";
					string raw = Arg( 2 );
					UeValue val = int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv ) ? UeValue.FromInt( iv )
						: float.TryParse( raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv ) ? UeValue.FromFloat( fv )
						: raw.Equals( "True", StringComparison.OrdinalIgnoreCase ) ? UeValue.True
						: raw.Equals( "False", StringComparison.OrdinalIgnoreCase ) ? UeValue.False
						: UeValue.FromString( raw );
					obj.SetField( Arg( 1 ), val );
					return "ok";
				}
				case "call":
				{
					if ( !byName.TryGetValue( Arg( 0 ), out var obj ) ) return "";
					var callArgs = args.Skip( 2 ).Select( a => new UeSlot( UeValue.FromString( a ) ) ).ToArray();
					return vm.Call( obj, Arg( 1 ), callArgs ).AsString();
				}
				case "destroy":
				{
					return byName.TryGetValue( Arg( 0 ), out var obj ) && vm.DestroyActor( obj ) ? "ok" : "";
				}
				case "actors":
					return string.Join( ",", vm.Actors.Where( a => !a.Destroyed ).Select( a => a.Name ) );
				case "logs":
				{
					var text = string.Join( "\n", vm.Logs.Select( l => $"[{l.Tag}] {l.Message}" ) );
					vm.Logs.Clear();
					return text;
				}
				default:
					return "";
			}
		};
	}
}
