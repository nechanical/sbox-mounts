using System;
using System.Collections.Generic;
using System.Linq;
using NumVec3 = System.Numerics.Vector3;

namespace UnrealEngine2.Unreal.Vm;

/// <summary>
/// Server-side UE2 (KF1 v128) UnrealScript Virtual Machine for Workshop mutators and map scripting.
/// Sandboxed with instruction budgets, call-depth limits, and zero CLR codegen.
/// </summary>
public sealed class UeScriptVm
{
	public const int DefaultBudget = 200_000;
	public const int MaxCallDepth = 48;

	public UeScriptPackageLoader Loader { get; }
	public UeObject Level { get; }
	public UeObject Game { get; }
	public Random Rng { get; }

	public List<UeObject> Actors { get; } = new();
	public List<UeObject> Mutators { get; } = new();
	public List<(string Tag, string Message)> Logs { get; } = new();
	public List<(UeObject Target, string WeaponClass)> GrantedWeapons { get; } = new();

	/// <summary>
	/// Optional host callback for world side effects (GiveWeapon, TriggerEvent, UnTriggerEvent,
	/// PlaySound, SpawnActor, DestroyActor, BroadcastMessage, SetLocation, SetRotation, SetTimer, etc.).
	/// </summary>
	public Func<string, UeObject, UeSlot[], UeValue> OnHostCall { get; set; }

	/// <summary>Optional custom spawner hook (e.g., to attach host metadata or LevelRules tables).</summary>
	public Action<UeObject> OnActorSpawned { get; set; }

	/// <summary>Optional hook called when an actor is destroyed.</summary>
	public Action<UeObject> OnActorDestroyed { get; set; }

	/// <summary>If true, SpawnActor runs active mutators' CheckReplacement before PostBeginPlay.</summary>
	public bool RunMutatorCheckReplacement { get; set; } = true;

	public int Budget = DefaultBudget;
	int _callDepth;
	bool _stepping;
	int _nextObjectId = 1;
	float _timeSeconds;

	public float TimeSeconds => _timeSeconds;
	internal bool IsExecuting => _callDepth > 0 || _stepping;

	internal void ChargeWork( int units )
	{
		if ( units > Budget ) throw new UeScriptException( "script execution budget exceeded" );
		Budget -= units;
	}

	public UeScriptVm( UeScriptPackageLoader loader, int netMode = 0, int? randomSeed = null )
	{
		Loader = loader ?? new UeScriptPackageLoader( null );
		Rng = randomSeed.HasValue ? new Random( randomSeed.Value ) : new Random();

		var levelCls = Loader.FindClass( "Engine.LevelInfo" );
		var gameCls = Loader.FindClass( "KFMod.KFGameType" );
		var rulesCls = Loader.FindClass( "KFMod.KFLevelRules" );
		Game = CreateObject( gameCls, "KFGameType0" );
		Level = CreateObject( levelCls, "LevelInfo0" );
		var levelRules = CreateObject( rulesCls, "KFLevelRules0" );
		foreach ( var arrName in new[] { "ItemForSale", "MediItemForSale", "SuppItemForSale", "ShrpItemForSale", "CommItemForSale", "BersItemForSale", "FireItemForSale", "DemoItemForSale", "NeutItemForSale" } )
			if ( !levelRules.Fields.ContainsKey( arrName ) )
				levelRules.SetField( arrName, UeValue.FromArray( new UeArray( () => UeValue.Null ) ) );
		Level.SetField( "Game", UeValue.FromObject( Game ) );
		Level.SetField( "NetMode", UeValue.FromInt( netMode ) );
		Level.SetField( "TimeSeconds", UeValue.FromFloat( 0f ) );
		Level.SetField( "bStartup", UeValue.True );
		Game.SetField( "Level", UeValue.FromObject( Level ) );
		Game.SetField( "KFLRules", UeValue.FromObject( levelRules ) );
		levelRules.SetField( "Level", UeValue.FromObject( Level ) );
		Actors.Add( Level );
		Actors.Add( Game );
		Actors.Add( levelRules );
	}

	public UeObject CreateObject( UeClass cls, string name = null, UeObject outer = null )
	{
		if ( IsExecuting ) ChargeWork( 8 );
		string objName = string.IsNullOrEmpty( name ) ? $"{cls?.ObjectName ?? "Object"}_{_nextObjectId++}" : name;
		var obj = new UeObject( cls, objName, outer ) { Vm = this };
		if ( cls != null && cls.IsA( "Actor" ) )
		{
			obj.SetField( "Level", UeValue.FromObject( Level ) );
			if ( !obj.Fields.ContainsKey( "Role" ) )
				obj.SetField( "Role", UeValue.FromByte( 4 ) ); // ROLE_Authority
			if ( !obj.Fields.ContainsKey( "RemoteRole" ) )
				obj.SetField( "RemoteRole", UeValue.FromByte( 2 ) ); // ROLE_SimulatedProxy
			if ( !obj.Fields.ContainsKey( "Tag" ) )
				obj.SetField( "Tag", UeValue.FromName( cls.ObjectName ) );
		}
		return obj;
	}

	public UeObject SpawnActor( string className, UeObject owner = null, string tag = null, NumVec3? location = null, UeRotator? rotation = null, bool runLifecycle = true )
	{
		var cls = Loader.FindClass( className );
		if ( cls == null ) return null;
		return SpawnActor( cls, owner, tag, location, rotation, runLifecycle );
	}

	public UeObject SpawnActor( UeClass cls, UeObject owner = null, string tag = null, NumVec3? location = null, UeRotator? rotation = null, bool runLifecycle = true )
	{
		if ( cls == null ) return null;
		if ( cls.SourceExport == null && Loader.FindClass( cls.QualifiedName ) is { SourceExport: not null } resolved )
			cls = resolved;
		if ( cls.IsAbstract ) return null;
		if ( Actors.Count >= 16_384 ) throw new UeScriptException( "script actor limit exceeded" );
		var actor = CreateObject( cls );
		actor.SetField( "Level", UeValue.FromObject( Level ) );
		if ( owner != null ) actor.SetField( "Owner", UeValue.FromObject( owner ) );
		if ( !string.IsNullOrEmpty( tag ) ) actor.SetField( "Tag", UeValue.FromName( tag ) );
		if ( location.HasValue ) actor.SetField( "Location", UeValue.FromVector( location.Value ) );
		if ( rotation.HasValue ) actor.SetField( "Rotation", UeValue.FromRotator( rotation.Value ) );

		Actors.Add( actor );
		OnActorSpawned?.Invoke( actor );
		HostCallback( "SpawnActor", actor, [] );

		if ( runLifecycle )
		{
			// Run active mutators' CheckReplacement (skip for mutators themselves).
			if ( RunMutatorCheckReplacement && !cls.IsA( "Mutator" ) && Mutators.Count > 0 )
			{
				if ( !RunCheckReplacement( actor ) )
				{
					DestroyActor( actor );
					return null;
				}
			}

			Call( actor, "PreBeginPlay", [] );
			if ( !actor.Destroyed ) Call( actor, "BeginPlay", [] );
			if ( !actor.Destroyed ) Call( actor, "PostBeginPlay", [] );
			if ( !actor.Destroyed )
			{
				var autoState = cls.FindAutoState();
				if ( autoState != null ) GotoState( actor, autoState.Name, "Begin" );
			}
		}

		return actor.Destroyed ? null : actor;
	}

	public UeObject AddMutator( string className, bool runLifecycle = true )
	{
		var cls = Loader.FindClass( className );
		if ( cls == null ) return null;
		return AddMutator( cls, runLifecycle );
	}

	public UeObject AddMutator( UeClass cls, bool runLifecycle = true )
	{
		var mut = SpawnActor( cls, runLifecycle: false );
		if ( mut == null ) return null;
		if ( Mutators.Count == 0 )
			Game.SetField( "BaseMutator", UeValue.FromObject( mut ) );
		else
			Mutators[^1].SetField( "NextMutator", UeValue.FromObject( mut ) );
		Mutators.Add( mut );
		if ( runLifecycle )
		{
			Call( mut, "PreBeginPlay", [] );
			if ( !mut.Destroyed ) Call( mut, "PostBeginPlay", [] );
			if ( !mut.Destroyed )
			{
				var autoState = cls.FindAutoState();
				if ( autoState != null ) GotoState( mut, autoState.Name, "Begin" );
			}
		}
		return mut;
	}

	public bool ReplaceActor( UeObject other, string className )
	{
		if ( other == null || string.IsNullOrWhiteSpace( className ) ) return false;
		var cls = Loader.FindClass( className );
		if ( cls == null || cls.IsAbstract ) return false;
		var owner = other.GetField( "Owner" ).AsObject;
		string tag = other.GetField( "Tag" ).AsName();
		var loc = other.GetField( "Location" ).AsVector();
		var rot = other.GetField( "Rotation" ).AsRotator();
		bool prevCheck = RunMutatorCheckReplacement;
		RunMutatorCheckReplacement = false;
		try
		{
			var replacement = SpawnActor( cls, owner, tag, loc, rot );
			if ( replacement == null ) return false;
			HostCallback( "ReplaceWith", other, [new UeSlot( UeValue.FromObject( replacement ) ), new UeSlot( UeValue.FromString( className ) )] );
			return true;
		}
		finally { RunMutatorCheckReplacement = prevCheck; }
	}

	public bool RunCheckReplacement( UeObject other )
	{
		byte superRelevant = 0;
		foreach ( var mut in Mutators.ToArray() )
		{
			if ( mut.Destroyed ) continue;
			var args = new[]
			{
				new UeSlot( UeValue.FromObject( other ) ),
				new UeSlot( UeValue.FromByte( superRelevant ), v => superRelevant = v.AsByte() )
			};
			var keep = Call( mut, "CheckReplacement", args );
			if ( !keep.IsNone && !keep.AsBool() ) return false;
		}
		return true;
	}

	public void RunModifyPlayer( UeObject pawn )
	{
		if ( pawn == null || Game.GetField( "BaseMutator" ).AsObject is not { Destroyed: false } head ) return;
		Call( head, "ModifyPlayer", [new UeSlot( UeValue.FromObject( pawn ) )] );
	}

	public void RunMutate( string command, UeObject sender )
	{
		if ( Game.GetField( "BaseMutator" ).AsObject is not { Destroyed: false } head ) return;
		Call( head, "Mutate", [new UeSlot( UeValue.FromString( command ) ), new UeSlot( UeValue.FromObject( sender ) )] );
	}

	public void RunScoreKill( UeObject killer, UeObject killed )
	{
		foreach ( var mut in Mutators.ToArray() )
		{
			if ( mut.Destroyed ) continue;
			Call( mut, "ScoreKill", [new UeSlot( UeValue.FromObject( killer ) ), new UeSlot( UeValue.FromObject( killed ) )] );
		}
	}

	public int RunNetDamage( int originalDamage, int damage, UeObject injured, UeObject instigatedBy, NumVec3 hitLocation, NumVec3 momentum, UeClass damageType )
	{
		int current = damage;
		foreach ( var mut in Mutators.ToArray() )
		{
			if ( mut.Destroyed ) continue;
			var args = new[]
			{
				new UeSlot( UeValue.FromInt( originalDamage ) ),
				new UeSlot( UeValue.FromInt( current ) ),
				new UeSlot( UeValue.FromObject( injured ) ),
				new UeSlot( UeValue.FromObject( instigatedBy ) ),
				new UeSlot( UeValue.FromVector( hitLocation ) ),
				new UeSlot( UeValue.FromVector( momentum ) ),
				new UeSlot( UeValue.FromClass( damageType ) )
			};
			var res = Call( mut, "NetDamage", args );
			if ( !res.IsNone ) current = res.AsInt();
		}
		return current;
	}

	public bool RunPreventDeath( UeObject killed, UeObject killer, UeClass damageType, NumVec3 hitLocation )
	{
		foreach ( var mut in Mutators.ToArray() )
		{
			if ( mut.Destroyed ) continue;
			var res = Call( mut, "PreventDeath", [
				new UeSlot( UeValue.FromObject( killed ) ),
				new UeSlot( UeValue.FromObject( killer ) ),
				new UeSlot( UeValue.FromClass( damageType ) ),
				new UeSlot( UeValue.FromVector( hitLocation ) )
			] );
			if ( res.AsBool() ) return true;
		}
		return false;
	}

	public void RunTouch( UeObject actor, UeObject other )
	{
		if ( actor == null || actor.Destroyed ) return;
		Call( actor, "Touch", [new UeSlot( UeValue.FromObject( other ) )] );
	}

	public void RunUnTouch( UeObject actor, UeObject other )
	{
		if ( actor == null || actor.Destroyed ) return;
		Call( actor, "UnTouch", [new UeSlot( UeValue.FromObject( other ) )] );
	}

	public void RunTakeDamage( UeObject actor, int damage, UeObject instigatedBy, NumVec3 hitLocation, NumVec3 momentum, UeClass damageType )
	{
		if ( actor == null || actor.Destroyed ) return;
		Call( actor, "TakeDamage", [
			new UeSlot( UeValue.FromInt( damage ) ),
			new UeSlot( UeValue.FromObject( instigatedBy ) ),
			new UeSlot( UeValue.FromVector( hitLocation ) ),
			new UeSlot( UeValue.FromVector( momentum ) ),
			new UeSlot( UeValue.FromClass( damageType ) )
		] );
	}

	public bool DestroyActor( UeObject actor )
	{
		if ( actor == null || actor.Destroyed ) return false;
		actor.Destroyed = true;
		actor.TimerRate = 0f;
		actor.TimerRemaining = 0f;
		actor.StatePc = -1;

		int mutatorIndex = Mutators.IndexOf( actor );
		if ( mutatorIndex >= 0 )
		{
			Mutators.RemoveAt( mutatorIndex );
			var next = UeValue.FromObject( mutatorIndex < Mutators.Count ? Mutators[mutatorIndex] : null );
			if ( mutatorIndex == 0 )
				Game.SetField( "BaseMutator", next );
			else
				Mutators[mutatorIndex - 1].SetField( "NextMutator", next );
		}

		Call( actor, "Destroyed", [] );
		OnActorDestroyed?.Invoke( actor );
		HostCallback( "DestroyActor", actor, [] );
		return true;
	}

	public void TriggerEvent( string eventName, UeObject other = null, UeObject instigator = null )
	{
		if ( string.IsNullOrEmpty( eventName ) || eventName.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
			return;
		HostCallback( "TriggerEvent", other, [new UeSlot( UeValue.FromName( eventName ) ), new UeSlot( UeValue.FromObject( other ) ), new UeSlot( UeValue.FromObject( instigator ) )] );
		foreach ( var actor in Actors.ToArray() )
		{
			if ( actor.Destroyed ) continue;
			if ( actor.GetField( "Tag" ).AsName().Equals( eventName, StringComparison.OrdinalIgnoreCase ) )
				Call( actor, "Trigger", [new UeSlot( UeValue.FromObject( other ) ), new UeSlot( UeValue.FromObject( instigator ) )] );
		}
	}

	public void UnTriggerEvent( string eventName, UeObject other = null, UeObject instigator = null )
	{
		if ( string.IsNullOrEmpty( eventName ) || eventName.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
			return;
		HostCallback( "UnTriggerEvent", other, [new UeSlot( UeValue.FromName( eventName ) ), new UeSlot( UeValue.FromObject( other ) ), new UeSlot( UeValue.FromObject( instigator ) )] );
		foreach ( var actor in Actors.ToArray() )
		{
			if ( actor.Destroyed ) continue;
			if ( actor.GetField( "Tag" ).AsName().Equals( eventName, StringComparison.OrdinalIgnoreCase ) )
				Call( actor, "UnTrigger", [new UeSlot( UeValue.FromObject( other ) ), new UeSlot( UeValue.FromObject( instigator ) )] );
		}
	}

	void SetTimeSeconds( float time )
	{
		_timeSeconds = time;
		Level.SetField( "TimeSeconds", UeValue.FromFloat( time ) );
		Level.SetField( "bStartup", UeValue.False );
	}

	void FireTimer( UeObject actor )
	{
		if ( actor.TimerLoop ) actor.TimerRemaining = actor.TimerRate;
		else { actor.TimerRate = 0f; actor.TimerRemaining = 0f; }
		if ( !actor.DisabledProbes.Contains( "Timer" ) )
			Call( actor, "Timer", [] );
	}

	// Match configuration rebuilds a fresh VM for each snapshot. Run its timers
	// in deadline order so callbacks can cancel, repeat or schedule other timers.
	internal double ReplayTimers( double elapsed )
	{
		if ( !double.IsFinite( elapsed ) || elapsed > float.MaxValue )
			throw new ArgumentOutOfRangeException( nameof( elapsed ) );
		if ( _stepping || _callDepth > 0 ) throw new InvalidOperationException( "Script timer replay is already active" );
		_stepping = true;
		Budget = DefaultBudget;
		try { return ReplayActorTimers( elapsed ); }
		finally { _stepping = false; }
	}

	double ReplayActorTimers( double elapsed )
	{
		double time = _timeSeconds;
		elapsed = Math.Max( elapsed, time );

		static bool ActiveTimer( UeObject actor ) => !actor.Destroyed && actor.TimerRate > 0f && float.IsFinite( actor.TimerRemaining );
		while ( true )
		{
			ChargeWork( Actors.Count + 1 );
			UeObject next = null;
			float delay = float.PositiveInfinity;
			foreach ( var actor in Actors )
			{
				if ( !ActiveTimer( actor ) ) continue;
				float candidate = Math.Max( 0f, actor.TimerRemaining );
				if ( candidate >= delay ) continue;
				delay = candidate;
				next = actor;
			}

			double deadline = time + delay;
			double until = Math.Min( elapsed, deadline );
			float delta = (float)(until - time);
			if ( delta > 0f )
			{
				ChargeWork( Actors.Count );
				foreach ( var actor in Actors )
					if ( ActiveTimer( actor ) ) actor.TimerRemaining = Math.Max( 0f, actor.TimerRemaining - delta );
				SetTimeSeconds( (float)until );
			}

			if ( next == null || deadline > elapsed ) return deadline;
			time = deadline;
			FireTimer( next );
		}
	}

	/// <summary>
	/// Advances simulation time by <paramref name="deltaTime"/> seconds: updates timers, resumes latent Sleep()
	/// state blocks, and invokes Tick(deltaTime) on active scripted actors.
	/// </summary>
	public void Step( float deltaTime )
	{
		if ( _stepping || _callDepth > 0 || deltaTime <= 0f || !float.IsFinite( _timeSeconds + deltaTime ) ) return;
		_stepping = true;
		Budget = DefaultBudget;
		try { StepActors( deltaTime ); }
		finally { _stepping = false; }
	}

	void StepActors( float deltaTime )
	{
		SetTimeSeconds( _timeSeconds + deltaTime );

		// 1. Fire actor timers
		ChargeWork( Actors.Count );
		foreach ( var actor in Actors.ToArray() )
		{
			if ( actor.Destroyed || actor.TimerRate <= 0f ) continue;
			actor.TimerRemaining -= deltaTime;
			if ( actor.TimerRemaining <= 0f )
				FireTimer( actor );
		}

		// 2. Resume sleeping state machines
		ChargeWork( Actors.Count );
		foreach ( var actor in Actors.ToArray() )
		{
			if ( actor.Destroyed || actor.StatePc < 0 || string.IsNullOrEmpty( actor.StateName ) ) continue;
			if ( actor.LatentSleepRemaining > 0f )
			{
				actor.LatentSleepRemaining -= deltaTime;
				if ( actor.LatentSleepRemaining <= 0f )
				{
					actor.LatentSleepRemaining = 0f;
					ResumeState( actor );
				}
			}
		}

		// 3. Fire Tick(deltaTime) on actors with scripted Tick methods
		var dtSlot = new[] { new UeSlot( UeValue.FromFloat( deltaTime ) ) };
		ChargeWork( Actors.Count );
		foreach ( var actor in Actors.ToArray() )
		{
			if ( actor.Destroyed || actor.DisabledProbes.Contains( "Tick" ) ) continue;
			var fn = actor.Class?.FindMethod( "Tick", actor.StateName );
			if ( fn != null && (fn.Export != null || fn.NativeOverride != null) )
				Call( actor, "Tick", dtSlot );
		}

		// Compact destroyed actors periodically
		Actors.RemoveAll( a => a.Destroyed );
	}

	public void GotoState( UeObject actor, string stateName, string label = "Begin" )
	{
		if ( actor == null || actor.Destroyed ) return;
		if ( string.Equals( stateName, "None", StringComparison.OrdinalIgnoreCase ) ) stateName = "";

		bool changing = !string.Equals( actor.StateName, stateName, StringComparison.OrdinalIgnoreCase );
		if ( changing && !string.IsNullOrEmpty( actor.StateName ) )
			Call( actor, "EndState", [] );

		actor.StateGeneration++;
		actor.StateName = stateName;
		actor.StatePc = -1;
		actor.LatentSleepRemaining = 0f;
		actor.WaitingForAnim = false;

		if ( changing && !string.IsNullOrEmpty( stateName ) )
			Call( actor, "BeginState", [] );

		if ( string.IsNullOrEmpty( stateName ) ) return;

		var state = actor.Class?.FindState( stateName );
		if ( state == null ) return;

		var body = UeScriptCompiler.CompileState( state );
		if ( body == null || body.Instructions.Length == 0 ) return;

		int startPc = 0;
		if ( !string.IsNullOrEmpty( label ) && body.Labels.TryGetValue( label, out int lpc ) )
			startPc = lpc;
		else if ( !string.IsNullOrEmpty( label ) && !label.Equals( "Begin", StringComparison.OrdinalIgnoreCase ) )
			return; // Requested label not present

		actor.StatePc = startPc;
		ResumeState( actor );
	}

	public void ResumeState( UeObject actor )
	{
		if ( actor == null || actor.Destroyed || actor.StatePc < 0 || string.IsNullOrEmpty( actor.StateName ) )
			return;
		var state = actor.Class?.FindState( actor.StateName );
		if ( state == null ) { actor.StatePc = -1; return; }
		var body = UeScriptCompiler.CompileState( state );
		if ( body == null ) { actor.StatePc = -1; return; }

		bool topLevel = _callDepth == 0;
		if ( topLevel && !_stepping ) Budget = DefaultBudget;
		if ( ++_callDepth > MaxCallDepth )
		{
			_callDepth--;
			throw new UeScriptException( $"call depth exceeded resuming state {actor.StateName}" );
		}
		try
		{
			var frame = new UeFrame( this, actor );
			UeScriptCompiler.Execute( body, frame, startPc: actor.StatePc, isStateExecution: true );
		}
		finally { _callDepth--; }
	}

	public UeValue Call( UeObject target, string name, UeSlot[] args, UnrealObjectRef? directRef = null,
		UnrealPackage callerPkg = null, bool isGlobal = false, UeClass classContext = null )
	{
		if ( target == null && classContext == null ) return UeValue.Null;
		bool topLevel = _callDepth == 0;
		if ( topLevel && !_stepping ) Budget = DefaultBudget;
		if ( ++_callDepth > MaxCallDepth )
		{
			_callDepth--;
			throw new UeScriptException( $"call depth exceeded calling {name}" );
		}

		try
		{
			ChargeWork( 1 );
			UeFunction fn = null;
			if ( directRef.HasValue && !directRef.Value.IsNull )
				fn = Loader.ResolveFunction( callerPkg, directRef.Value );
			if ( fn == null )
			{
				var cls = classContext ?? target?.Class;
				fn = cls?.FindMethod( name, target?.StateName, skipState: isGlobal );
			}

			if ( fn == null )
			{
				if ( UeScriptNatives.TryInvokeBuiltinMethod( this, target, name, args, out var builtinRes ) )
					return builtinRes;
				return HostCallback( name, target, args );
			}

			if ( fn.NativeOverride != null )
				return fn.NativeOverride( this, target, args );

			Loader.EnsureFunctionMetadata( fn );

			if ( fn.IsNative )
			{
				if ( UeScriptNatives.TryInvokeBuiltinMethod( this, target, fn.Name, args, out var nativeRes ) )
					return nativeRes;
				if ( fn.NativeIndex != 0 )
				{
					var frame = new UeFrame( this, target );
					return UeScriptNatives.InvokeEvaluated( frame, target, fn.NativeIndex, args ).Value;
				}
				return HostCallback( fn.Name, target, args );
			}

			// Retail Engine.Mutator / Engine.Actor / Gameplay.ScriptedAction base shims when bytecode is empty or delegated to host.
			if ( fn.Export == null )
			{
				if ( UeScriptNatives.TryInvokeBuiltinMethod( this, target, fn.Name, args, out var shimRes ) )
					return shimRes;
				return UeValue.Null;
			}

			var body = UeScriptCompiler.CompileFunction( fn );
			if ( fn.IsNative )
			{
				if ( UeScriptNatives.TryInvokeBuiltinMethod( this, target, fn.Name, args, out var nativeRes ) )
					return nativeRes;
				if ( fn.NativeIndex != 0 )
				{
					var frame = new UeFrame( this, target );
					return UeScriptNatives.InvokeEvaluated( frame, target, fn.NativeIndex, args ).Value;
				}
				return HostCallback( fn.Name, target, args );
			}
			if ( body == null || body.Instructions.Length == 0 )
			{
				if ( UeScriptNatives.TryInvokeBuiltinMethod( this, target, fn.Name, args, out var emptyRes ) )
					return emptyRes;
				return UeValue.Null;
			}

			var callFrame = new UeFrame( this, target );
			foreach ( var (localName, factory) in fn.LocalTemplates )
				callFrame.Locals[localName] = factory();

			int count = Math.Min( args.Length, fn.Parameters.Length );
			for ( int i = 0; i < count; i++ )
			{
				var param = fn.Parameters[i];
				var val = args[i].Value;
				if ( !val.IsNone || !callFrame.Locals.ContainsKey( param.Name ) )
					callFrame.Locals[param.Name] = val.DeepCopy( ref Budget );
			}

			var ret = UeScriptCompiler.Execute( body, callFrame );

			// Write back `out` parameters.
			for ( int i = 0; i < count; i++ )
			{
				if ( fn.Parameters[i].IsOut && args[i].IsWritable && callFrame.Locals.TryGetValue( fn.Parameters[i].Name, out var outVal ) )
					args[i].Write( outVal );
			}

			return ret;
		}
		finally
		{
			_callDepth--;
		}
	}

	public List<UeObject> FindActors( UeClass baseClass, string matchTag = null, bool dynamicOnly = false, UeObject ownerFilter = null )
	{
		if ( IsExecuting ) ChargeWork( Actors.Count );
		var results = new List<UeObject>();
		foreach ( var actor in Actors )
		{
			if ( actor.Destroyed ) continue;
			if ( dynamicOnly && actor.GetField( "bStatic" ).AsBool() ) continue;
			if ( baseClass != null && (actor.Class == null || !actor.Class.IsChildOf( baseClass )) ) continue;
			if ( ownerFilter != null && !ReferenceEquals( actor.GetField( "Owner" ).AsObject, ownerFilter ) ) continue;
			if ( !string.IsNullOrEmpty( matchTag ) && !matchTag.Equals( "None", StringComparison.OrdinalIgnoreCase ) )
			{
				if ( !actor.GetField( "Tag" ).AsName().Equals( matchTag, StringComparison.OrdinalIgnoreCase ) )
					continue;
			}
			results.Add( actor );
		}
		return results;
	}

	public List<UeObject> FindActorsInRadius( UeClass baseClass, NumVec3 origin, float radius )
	{
		if ( IsExecuting ) ChargeWork( Actors.Count );
		float rSq = radius * radius;
		var results = new List<UeObject>();
		foreach ( var actor in Actors )
		{
			if ( actor.Destroyed ) continue;
			if ( baseClass != null && (actor.Class == null || !actor.Class.IsChildOf( baseClass )) ) continue;
			var pos = actor.GetField( "Location" ).AsVector();
			if ( NumVec3.DistanceSquared( origin, pos ) <= rSq )
				results.Add( actor );
		}
		return results;
	}

	internal void EmitLog( string message, string tag )
	{
		ChargeWork( (message?.Length ?? 0) + (tag?.Length ?? 0) + 1 );
		Logs.Add( (tag ?? "ScriptLog", message ?? "") );
	}

	internal void RecordGrantedWeapon( UeObject target, string weaponClass ) => GrantedWeapons.Add( (target, weaponClass) );

	internal UeValue HostCallback( string name, UeObject target, UeSlot[] args )
		=> OnHostCall != null ? OnHostCall( name, target, args ) : UeValue.Null;
}
