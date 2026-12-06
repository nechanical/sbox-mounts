using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NumVec3 = System.Numerics.Vector3;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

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

	List<string> _cachedIniTexts;
	UeScriptPackageLoader _sharedVmLoader;

	static readonly HashSet<string> BenignNonGameplayMethods = new( StringComparer.OrdinalIgnoreCase )
	{
		// UT2004 bot AI rating boilerplate
		"BestMode", "GetAIRating", "RecommendRangedAttack", "RecommendLongRangedAttack", "SuggestAttackStyle",
		// Asset preloading & KF1 settings menu
		"PreloadAssets", "UnloadAssets", "FillPlayInfo", "GetDescriptionText", "GetDisplayText",
		// Client-only 2D/portal scope & cosmetic FX helpers
		"SetZoomBlendColor", "RenderOverlays", "RenderTexture", "ShouldDrawPortal", "TexSize",
		"AdjustIngameScope", "UpdateScopeMode", "pPitch", "pYaw", "pfov", "PreTravelCleanUp",
		"FlashMuzzleFlash", "DrawMuzzleFlash", "InitEffects", "DestroyEffects", "ShakeView",
		"PlayDyingSound", "StopBurnFX", "PlayTakeHit"
	};

	internal static bool IsBenignNonGameplayMethod( string name ) =>
		!string.IsNullOrEmpty( name ) && BenignNonGameplayMethods.Contains( name );

	UeScriptPackageLoader CreateVmLoader()
	{
		var loader = new UeScriptPackageLoader( ( requester, reference, out owner, out export ) =>
			TryResolveObject( requester, reference, ".u", out owner, out export, "Class" ) );
		if ( _cachedIniTexts == null )
		{
			var list = new List<string>();
			foreach ( var iniPath in ScriptConfigFiles )
			{
				try
				{
					var bytes = ReadFileBytes( iniPath, 2 * 1024 * 1024 );
					if ( bytes.Length > 0 )
						list.Add( Encoding.UTF8.GetString( bytes ) );
				}
				catch ( Exception ex ) when ( ex is IOException or InvalidDataException )
				{
					Log.Warning( $"Skipping script config {iniPath}: {ex.Message}" );
				}
			}
			_cachedIniTexts = list;
		}
		foreach ( var text in _cachedIniTexts )
			loader.LoadIniText( text );
		return loader;
	}

	UeScriptPackageLoader GetSharedVmLoader() => _sharedVmLoader ??= CreateVmLoader();

	/// <summary>
	/// Generic UeScriptVm fallback adapter for any Weapon, FireMode, Projectile, Zed, or AnimNotify
	/// method rejected by the narrower float-register interpreter.
	/// </summary>
	ScriptFunction TryCompileGenericVmHook( UnrealPackage ownerPkg, UnrealExport ownerCls, string methodName, out string error )
	{
		error = null;
		try
		{
			var loader = GetSharedVmLoader();
			var cls = loader.LoadClass( ownerPkg, ownerCls );
			var fn = cls?.FindMethod( methodName );
			if ( fn == null ) { error = "method not found in VM class"; return null; }
			loader.EnsureFunctionMetadata( fn );
			if ( fn.Export != null ) UeScriptCompiler.CompileFunction( fn );
			return BuildGenericVmScriptFunction( ownerPkg, ownerCls, methodName );
		}
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or EndOfStreamException )
		{
			error = ex.Message;
			return null;
		}
	}

	/// <summary>
	/// Generic UeScriptVm fallback adapter for any Weapon, Projectile, Zed, or Controller State
	/// (including all state-scoped methods and inherited parent states).
	/// </summary>
	bool TryCompileGenericVmState( UnrealPackage ownerPkg, UnrealExport ownerCls, string stateName,
		Dictionary<string, ScriptFunction> compiled, string keyPrefix, out string error )
	{
		error = null;
		try
		{
			var loader = GetSharedVmLoader();
			var cls = loader.LoadClass( ownerPkg, ownerCls );
			var st = cls?.FindState( stateName );
			if ( st == null ) { error = "state not found in VM class"; return false; }
			if ( st.Export != null ) UeScriptCompiler.CompileState( st );
			foreach ( var (mName, mFn) in st.Methods )
			{
				loader.EnsureFunctionMetadata( mFn );
				if ( mFn.Export != null ) UeScriptCompiler.CompileFunction( mFn );
				compiled[keyPrefix + stateName + "." + mName] = BuildGenericVmScriptFunction( ownerPkg, ownerCls, mName, stateName );
			}
			compiled[keyPrefix + stateName] = BuildGenericVmScriptFunction( ownerPkg, ownerCls, "$state", stateName );
			return true;
		}
		catch ( Exception ex ) when ( ex is IOException or InvalidDataException or EndOfStreamException )
		{
			error = ex.Message;
			return false;
		}
	}

	ScriptFunction BuildGenericVmScriptFunction( UnrealPackage ownerPkg, UnrealExport ownerCls, string methodName, string stateName = null )
	{
		UeScriptVm vm = null;
		UeObject instance = null;
		UeObject instigator = null;
		UeObject fireMode0 = null;
		UeObject fireMode1 = null;

		return (values, call) =>
		{
			if ( vm == null )
			{
				var loader = CreateVmLoader();
				var cls = loader.LoadClass( ownerPkg, ownerCls );
				vm = new UeScriptVm( loader );
				instance = vm.CreateObject( cls, ownerCls.ObjectName );
				instigator = vm.CreateObject( loader.FindClass( "KFMod.KFHumanPawn" ) ?? loader.FindClass( "Engine.Pawn" ), "Instigator" );
				var fmCls = loader.EnsureSyntheticClass( "Engine", "WeaponFire", loader.FindClass( "Core.Object" ) );
				fireMode0 = vm.CreateObject( fmCls, "FireMode0" );
				fireMode1 = vm.CreateObject( fmCls, "FireMode1" );
				var fmArr = new UeArray( () => UeValue.Null );
				fmArr.Set( 0, UeValue.FromObject( fireMode0 ) );
				fmArr.Set( 1, UeValue.FromObject( fireMode1 ) );
				instance.SetField( "Instigator", UeValue.FromObject( instigator ) );
				instance.SetField( "Pawn", UeValue.FromObject( instigator ) );
				instance.SetField( "Owner", UeValue.FromObject( instigator ) );
				instance.SetField( "Weapon", UeValue.FromObject( instance ) );
				instance.SetField( "FireMode", UeValue.FromArray( fmArr ) );
			}

			// Sync incoming host float dictionary values into VM objects.
			if ( values != null )
			{
				if ( values.TryGetValue( "level.timeseconds", out float t ) )
					vm.Level.SetField( "TimeSeconds", UeValue.FromFloat( t ) );
				if ( values.TryGetValue( "level.netmode", out float nm ) )
					vm.Level.SetField( "NetMode", UeValue.FromInt( (int)nm ) );
				foreach ( var (k, v) in values )
				{
					if ( k.Length == 0 || k[0] == '$' || k.Contains( '.' ) || k.Contains( '[' ) ) continue;
					instance.SetField( k, UeValue.FromFloat( v ) );
				}
				if ( values.TryGetValue( "firemode[0].bisfiring", out float f0 ) )
					fireMode0.SetField( "bIsFiring", UeValue.FromBool( f0 != 0f ) );
				if ( values.TryGetValue( "firemode[1].bisfiring", out float f1 ) )
					fireMode1.SetField( "bIsFiring", UeValue.FromBool( f1 != 0f ) );
				if ( values.TryGetValue( "instigator.health", out float ih ) )
					instigator.SetField( "Health", UeValue.FromInt( (int)ih ) );
			}

			vm.OnHostCall = (cbName, cbTarget, cbArgs) =>
			{
				if ( call == null ) return UeValue.Null;
				string lower = cbName.ToLowerInvariant();
				if ( lower == "ammoamount" && values != null )
				{
					int mode = cbArgs.Length > 0 ? cbArgs[0].Value.AsInt() : 0;
					return UeValue.FromFloat( values.GetValueOrDefault( mode == 1 ? "$ammo1" : "$ammo0" ) );
				}
				if ( lower == "setbonescale" && values != null )
				{
					values["$boneslot"] = cbArgs.Length > 0 ? cbArgs[0].Value.AsFloat() : 0f;
					values["$bonescale"] = cbArgs.Length > 1 ? cbArgs[1].Value.AsFloat() : 1f;
					string bone = cbArgs.Length > 2 ? cbArgs[2].Value.AsName() : "";
					return UeValue.FromFloat( call( "setbonescale", bone ) );
				}
				if ( lower == "settimer" && values != null )
				{
					values["$timerrate"] = cbArgs.Length > 0 ? cbArgs[0].Value.AsFloat() : 0f;
					values["$timerloop"] = cbArgs.Length > 1 && cbArgs[1].Value.AsBool() ? 1f : 0f;
					return UeValue.Null;
				}
				string firstArg = cbArgs.Length > 0 ? cbArgs[0].Value.AsString() : "";
				return UeValue.FromFloat( call( lower, firstArg ) );
			};

			UeValue res;
			if ( methodName == "$state" && !string.IsNullOrEmpty( stateName ) )
			{
				vm.GotoState( instance, stateName, "Begin" );
				res = UeValue.One;
			}
			else
			{
				if ( !string.IsNullOrEmpty( stateName ) && !string.Equals( instance.StateName, stateName, StringComparison.OrdinalIgnoreCase ) )
					instance.StateName = stateName;
				var args = new List<UeSlot>();
				if ( values != null && values.TryGetValue( "$argument", out float a0 ) )
					args.Add( new UeSlot( UeValue.FromFloat( a0 ) ) );
				if ( values != null && values.TryGetValue( "$argument1", out float a1 ) )
					args.Add( new UeSlot( UeValue.FromFloat( a1 ) ) );
				res = vm.Call( instance, methodName, args.ToArray() );
			}

			// Sync scalar fields written by script back to host dictionary.
			if ( values != null )
			{
				foreach ( var (k, v) in instance.Fields )
				{
					if ( v.Kind is UeValueKind.Int or UeValueKind.Float or UeValueKind.Byte or UeValueKind.Bool )
						values[k.ToLowerInvariant()] = v.Kind == UeValueKind.Bool ? (v.AsBool() ? 1f : 0f) : v.AsFloat();
				}
			}
			return res.Kind == UeValueKind.Bool ? (res.AsBool() ? 1f : 0f) : res.AsFloat();
		};
	}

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
					loader.ApplyUnrealProperties( actor.Fields, cls.PropertyTemplates, cooked, pkg, cls.ArrayElementTypes );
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
				case "prevent_death":
				{
					var killed = GetOrCreatePawn( Arg( 0 ) );
					var killer = GetOrCreatePawn( Arg( 1 ) );
					var dmgCls = loader.FindClass( Arg( 2 ) );
					return vm.RunPreventDeath( killed, killer, dmgCls, NumVec3.Zero ) ? "1" : "0";
				}
				case "touch":
				{
					if ( byName.TryGetValue( Arg( 0 ), out var actor ) )
						vm.RunTouch( actor, GetOrCreatePawn( Arg( 1 ) ) );
					return "ok";
				}
				case "untouch":
				{
					if ( byName.TryGetValue( Arg( 0 ), out var actor ) )
						vm.RunUnTouch( actor, GetOrCreatePawn( Arg( 1 ) ) );
					return "ok";
				}
				case "take_damage":
				{
					if ( byName.TryGetValue( Arg( 0 ), out var actor ) )
						vm.RunTakeDamage( actor, IntArg( 1 ), GetOrCreatePawn( Arg( 2 ) ), NumVec3.Zero, NumVec3.Zero, loader.FindClass( Arg( 3 ) ) );
					return "ok";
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
