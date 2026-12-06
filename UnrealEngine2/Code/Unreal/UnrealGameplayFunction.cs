using System.IO;
using ScriptVector = System.Numerics.Vector3;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string, float>, System.Func<string, string, float>, float>;

namespace UnrealEngine2.Unreal;

/// <summary>Decodes a KF v128 UFunction once. Jump addresses refer to the expanded VM stream,
/// where compact package references and names occupy four bytes. No package code is loaded as CLR code.</summary>
internal sealed partial class UnrealGameplayFunction
{
	readonly Func<string, UnrealObjectRef?, int, ScriptFunction> resolve;
	readonly UnrealPackage pkg;
	readonly UnrealReader reader;
	readonly string hook;
	readonly bool stateCode;
	readonly Dictionary<string, int> labels = new( StringComparer.OrdinalIgnoreCase );
	ulong ignoreMask = ulong.MaxValue;
	static ulong ProbeBit( string name ) => name.ToLowerInvariant() switch
	{
		"tick" => 1ul << 36,
		"timer" => 1ul << 8,
		_ => 0
	};
	internal bool Ignores( string name ) => (~ignoreMask & ProbeBit( name )) != 0;
	internal void IgnoreInheritedProbe( string name ) => ignoreMask &= ~ProbeBit( name );
	internal bool Automatic { get; private set; }
	internal IReadOnlyDictionary<string, int> Labels => labels;
	internal ScriptFunction Body { get; private set; }

	internal static UnrealGameplayFunction DecodeState( UnrealPackage pkg, UnrealExport state, bool weapon, IReadOnlyDictionary<string, float> fields,
		Func<string, UnrealObjectRef?, int, ScriptFunction> resolver = null, bool controller = false, Action<string> transitionTarget = null, HashSet<string> childLabels = null )
	{
		var code = new UnrealGameplayFunction( pkg, state, weapon, fields, resolver, controller, transitionTarget );
		// Code under a fully shadowed label cannot be entered on this concrete controller.
		// Its probe mask, flags and state identity still participate in inheritance.
		if ( childLabels != null && code.LabelsAreShadowed( childLabels ) )
		{
			code.reader.Position += code.reader.Remaining - 22;
			code.Body = (_, _) => 0;
		}
		else code.Body = code.Build();
		code.reader.Skip( 8 ); // ProbeMask
		code.ignoreMask = code.reader.ReadUInt32() | ((ulong)code.reader.ReadUInt32() << 32);
		if ( !controller && code.ignoreMask != ulong.MaxValue )
			throw code.Bad( "state ignores engine events" );
		code.reader.ReadUInt16(); // LabelTableOffset
		code.Automatic = (code.reader.ReadUInt32() & 2) != 0;
		return code;
	}
	bool LabelsAreShadowed( HashSet<string> children )
	{
		int start = reader.Position, end = start + reader.Remaining;
		try
		{
			if ( end - start < 23 || reader.Buffer[end - 23] != 0x47 ) return false;
			reader.Position = end - 6;
			int offset = reader.ReadUInt16();
			if ( offset == ushort.MaxValue ) return true; // No declared labels.
			int bytes = size - offset - 1; // expanded name/int pairs followed by EndOfScript
			if ( children.Count == 0 || bytes < 8 || bytes % 8 != 0 || bytes / 8 > 257 ) return false;
			int entries = bytes / 8;
			int limit = end - 23;
			// A compact name occupies 1..5 bytes on disk. Validate the candidate all the
			// way to the final None/0xffff entry before eliding any bytecode.
			for ( int p = Math.Max( start, limit - 1 - entries * 9 ); p < limit - entries * 5; p++ )
			{
				if ( reader.Buffer[p] != 0x0c ) continue;
				reader.Position = p + 1;
				for ( int i = 0; i < entries; ++i )
				{
					int index = reader.ReadCompactIndex();
					int pc = reader.ReadInt32();
					if ( index < 0 || index >= pkg.Names.Length || reader.Position > limit ) break;
					string name = pkg.GetName( index );
					if ( i == entries - 1 )
					{
						if ( reader.Position == limit && pc == ushort.MaxValue && name.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) return true;
						break;
					}
					if ( pc < 0 || pc >= offset || !children.Contains( name ) ) break;
				}
			}
			return false;
		}
		finally { reader.Position = start; }
	}

	readonly bool weapon, controller;
	readonly Action<string> transitionTarget;
	readonly IReadOnlyDictionary<string, float> fields;
	readonly Dictionary<string, int> locals = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<int> parameters = new();
	readonly List<(int Address, byte Op, int Target, Expr Value)> instructions = new();
	readonly Dictionary<string,int> parameterOrder = new( StringComparer.OrdinalIgnoreCase );
	string receiver;
	int address, size, tokens, depth;

	sealed record Expr( Func<Frame, float> Read = null, string Path = null, string Name = null, int Local = -1, int? Index = null, Func<Frame, ScriptVector> Vector = null, bool ActorCall = false, bool ZeroVector = false, Func<Frame,float,float> Assign = null );
	readonly record struct Frame( Dictionary<string,float> Values, Func<string,string,float> Call, float[] Locals );
	static readonly Expr Nothing = new( f => 0f );

	internal static Func<Dictionary<string,float>,Func<string,string,float>,float> Decode(
		UnrealPackage pkg, UnrealExport function, bool weapon, IReadOnlyDictionary<string,float> fields,
		Func<string, UnrealObjectRef?, int, ScriptFunction> resolve = null, bool controller = false, Action<string> transitionTarget = null )
		=> new UnrealGameplayFunction( pkg, function, weapon, fields, resolve, controller, transitionTarget ).Build();

	UnrealGameplayFunction( UnrealPackage package, UnrealExport fn, bool isWeapon, IReadOnlyDictionary<string,float> initial, Func<string, UnrealObjectRef?, int, ScriptFunction> linker, bool isController, Action<string> onTransition, ActionNames names = null )
	{
		pkg = package;
		actionNames = names;
		stateCode = fn.ClassName == "State";
		hook = fn.ObjectName.ToLowerInvariant();
		weapon = isWeapon;
		controller = isController;
		transitionTarget = onTransition;
		fields = initial;
		resolve = linker;
		reader = pkg.CreateExportReader( fn );
		pkg.ReadObjectHeader( reader, fn );
		if ( pkg.Version != 128 || pkg.LicenseeVersion != 29 ) throw Bad( "package version" );
		for ( int i = 0; i < 3; i++ ) reader.ReadCompactIndex(); // Super, Next, ScriptText
		int child = reader.ReadCompactIndex();
		reader.ReadCompactIndex(); // FriendlyName
		if ( (controller || actionNames != null) && !stateCode )
		{
			var seen = new HashSet<int>();
			while ( child > 0 && seen.Add( child ) )
			{
				var property = pkg.ResolveRef( child ).LocalExport;
				if ( property == null || property.PackageIndex != fn.Index + 1 || !property.ClassName.EndsWith( "Property", StringComparison.Ordinal ) ) break;
				var data = pkg.CreateExportReader( property );
				pkg.ReadObjectHeader( data, property );
				data.ReadCompactIndex(); child = data.ReadCompactIndex(); data.Skip( 4 );
				uint flags = data.ReadUInt32();
				if ( (flags & 0x480) == 0x80 )
				{
					if ( actionNames != null && (flags & 0x100) != 0 ) throw Bad( "out parameter " + property.ObjectName );
					parameterOrder[property.FullName] = parameterOrder.Count;
				}
			}
		}
		reader.Skip( 12 ); // StructFlags, source line and offset
		size = reader.ReadInt32();
		if ( size is <= 0 or > 32768 ) throw Bad( "script size" );
	}

	InvalidDataException Bad( string reason ) => new( $"{hook} +{address}: {reason}" );
	byte Byte() { address++; return reader.ReadByte(); }
	int Word() { address += 2; return reader.ReadUInt16(); }
	int Ref() { address += 4; return reader.ReadCompactIndex(); }
	int Int() { address += 4; return reader.ReadInt32(); }
	float Float() { address += 4; return reader.ReadFloat(); }
	string Name() => pkg.GetName( Ref() ).ToLowerInvariant();
	UnrealObjectRef Object() => pkg.ResolveRef( Ref() );

	Func<Dictionary<string,float>,Func<string,string,float>,float> Build()
	{
		var starts = new Dictionary<int,int>();
		while ( address < size )
		{
			int start = address, target = -1;
			starts.Add( start, instructions.Count );
			byte op = Byte();
			Expr value;
			switch ( op )
			{
				case 0x47:
					if ( address != size ) throw Bad( "early EndOfScript" );
					value = Nothing;
					break;
				case 0x08 when stateCode: value = Nothing; break; // Stop
				case 0x0c when stateCode:
					while ( true )
					{
						var label = Name(); int offset = Int();
						if ( label == "none" ) break;
						if ( !labels.TryAdd( label, offset ) || labels.Count > 256 ) throw Bad( "invalid state label table" );
					}
					value = Nothing;
					break;
				case 0x0d when stateCode:
					var jump = Parse();
					if ( jump.Name == null ) throw Bad( "computed label" );
					value = new( Name: jump.Name, Read: _ => 0 );
					break;
				case 0x06: target = Word(); value = Nothing; break;
				case 0x07: target = Word(); value = Parse(); break;
				case 0x04: value = Parse(); break;
				default: value = ParseOp( op ); break;
			}
			if ( instructions.Count > 1024 ) throw Bad( "instruction limit" );
			instructions.Add( (start, op, target, Value( value )) );
		}
		if ( address != size || instructions[^1].Op != 0x47 ) throw Bad( "invalid script boundary" );
		for ( int i = 0; i < instructions.Count; i++ )
		{
			var ins = instructions[i];
			if ( ins.Target < 0 ) continue;
			if ( (!stateCode && actionNames == null && ins.Target <= ins.Address) || !starts.TryGetValue( ins.Target, out var index ) ) throw Bad( "backward or invalid jump" );
			instructions[i] = (ins.Address, ins.Op, index, ins.Value);
		}
		foreach ( var (label, offset) in labels.ToArray() )
		{
			if ( !starts.TryGetValue( offset, out int pc ) ) throw Bad( "unaligned state label " + label );
			labels[label] = pc;
		}
		for ( int i = 0; i < instructions.Count; i++ )
		{
			var ins = instructions[i];
			if ( ins.Op != 0x0d || controller ) continue;
			if ( !labels.TryGetValue( ins.Value.Name, out int pc ) ) throw Bad( "unknown local label " + ins.Value.Name );
			instructions[i] = (ins.Address, 6, pc, Nothing);
		}
		var program = instructions.ToArray();
		int slots = locals.Count;
		var args = locals.Where( p => parameters.Contains( p.Value ) ).Select( p =>
		{
			if ( (controller || actionNames != null) && !parameterOrder.ContainsKey( p.Key ) ) throw Bad( "unresolved parameter " + p.Key );
			int order = controller || actionNames != null ? parameterOrder[p.Key] : 0;
			return (Slot: p.Value, Key: order == 0 ? "$argument" : "$argument" + order);
		} ).ToArray();
		return (values, call) =>
		{
			var frame = new Frame( values, call, slots == 0 ? Array.Empty<float>() : new float[slots] );
			foreach ( var arg in args ) frame.Locals[arg.Slot] = values.GetValueOrDefault( arg.Key );
			int pc = stateCode ? (int)values.GetValueOrDefault( "$pc", -1 ) : 0;
			float generation = values.GetValueOrDefault( "$generation" );
			for ( int steps = 0; pc >= 0 && pc < program.Length; )
			{
				var ins = program[pc++];
				if ( actionNames != null && --values["$fuel"] < 0 ) throw Bad( "action execution limit" );
				if ( ins.Op is 0x47 or 0x08 or 0x0c || ++steps > 2048 )
				{
					if ( stateCode ) values["$pc"] = -1;
					return 0f;
				}
				if ( ins.Op == 0x0d && controller )
				{
					float previousBody = values["$body"];
					if ( call( "statelabel", ins.Value.Name ) == 0 ) return 0;
					if ( previousBody != values["$body"] ) { values["$relabel"] = 1; return 0; }
					pc = (int)values["$pc"];
					continue;
				}
				float v = ins.Value.Read( frame );
				if ( stateCode )
				{
					if ( values.GetValueOrDefault( "$generation" ) != generation ) return 0;
					if ( values.GetValueOrDefault( "$wait" ) != 0 ) { values["$pc"] = pc; return 0; }
				}
				if ( ins.Op == 0x04 ) return v;
				if ( ins.Op == 0x06 || (ins.Op == 0x07 && v == 0f) ) pc = ins.Target;
			}
			return 0f;
		};
	}

	Expr Parse()
	{
		if ( ++depth > 48 || ++tokens > 4096 ) throw Bad( "expression limit" );
		var value = ParseOp( Byte() );
		depth--;
		return value;
	}

	Expr Value( Expr e )
	{
		if ( e.Read != null ) return e;
		if ( BoundSequenceObject( e.Path ) ) return new( f => f.Values.GetValueOrDefault( e.Path ) );
		if ( MissingReceiver( e.Path ) ) return Nothing;
		if ( controller && e.Path == "scriptedfocus.bdeleteme" )
			return new( f => { f.Values["$goalactor"] = f.Values.GetValueOrDefault( "scriptedfocus" ); return f.Call( "actordeleted", "" ); } );
		if ( e.Local >= 0 ) return new( f => f.Locals[e.Local] );
		if ( e.Path == null ) throw Bad( "expected scalar" );
		string key = e.Path;
		if ( key.StartsWith( "default.", StringComparison.Ordinal ) && fields.TryGetValue( key[8..], out float constant ) )
			return new( f => constant );
		if ( key == "default.groundspeed" && !weapon ) return new( f => f.Values.GetValueOrDefault( key ) );
		if ( !(actionNames == null && HostField( key )) && !fields.ContainsKey( key ) ) throw Bad( "field " + key );
		var fallback = fields.GetValueOrDefault( key );
		return new( f => f.Values.GetValueOrDefault( key, fallback ) );
	}

	bool HostField( string key ) => key is "level.timeseconds" or "role"
		|| (controller && key is ("pawn" or "enemy" or "focus" or "movetarget" or "target" or "scriptedfocus" or "bfire" or "baltfire"
			or "pawn.physics" or "pawn.health" or "pawn.biswalking" or "pawn.bignoreplayfiring"))
		|| (weapon ? key is "bisaiming" or "baimingrifle" or "bisreloading" or "magammoremaining" or "magcapacity"
			or "instigator" or "instigator.physics" or "instigator.health" or "firemode[0].bisfiring" or "firemode[1].bisfiring"
			: key is "health" or "healthmax" or "bshotanim" or "physics" or "bdecapitated" or "bzapped" or "bstunned" or "bburnapplied"
				or "groundspeed" or "meleedamage" or "meleerange" or "collisionradius" or "target.health" or "target.collisionradius");

	Expr ParseOp( byte op )
	{
		switch ( op )
		{
			case 0x00:
			{
				var variable = Object();
				if ( variable.LocalExport is not { } prop || variable.ClassName is not
					("IntProperty" or "ByteProperty" or "FloatProperty" or "BoolProperty" or "ObjectProperty") && !(actionNames != null && variable.ClassName == "NameProperty") )
					throw Bad( "invalid local" );
				string key = variable.ObjectPath;
				if ( !locals.TryGetValue( key, out int index ) )
				{
					if ( locals.Count >= 64 ) throw Bad( "local limit" );
					locals.Add( key, index = locals.Count );
					var r = pkg.CreateExportReader( prop );
					pkg.ReadObjectHeader( r, prop );
					r.ReadCompactIndex(); r.ReadCompactIndex(); r.Skip( 4 );
					uint flags = r.ReadUInt32();
					if ( (flags & 0x80) != 0 && (flags & 0x400) == 0 )
					{
						if ( !controller && actionNames == null && parameters.Count != 0 ) throw Bad( "multiple parameters" );
						parameters.Add( index );
					}
				}
				return new( Local: index );
			}
			case 0x01: case 0x02:
			{
				var field = Object();
				if ( field.IsNull ) throw Bad( "missing field" );
				return new( Path: (op == 2 ? "default." : "") + field.ObjectName.ToLowerInvariant() );
			}
			case 0x0b: case 0x2a: return Nothing;
			case 0x0f: case 0x14:
			{
				var destination = Parse();
				if ( controller && (MissingReceiver( destination.Path ) || destination.Path == "myscript") )
				{
					var sourceObject = Parse();
					if ( (BoundSequenceObject( destination.Path ) || destination.Path == "myscript") && (sourceObject == Nothing || BoundSequenceObject( sourceObject.Path )) )
						return new( f => f.Values[destination.Path] = sourceObject == Nothing ? 0 : f.Values.GetValueOrDefault( sourceObject.Path ) );
					if ( sourceObject != Nothing && !MissingReceiver( sourceObject.Path ) ) throw Bad( "unbound object assignment to " + destination.Path );
					return Nothing;
				}
				if ( controller && destination.Path == "pawn.acceleration" )
				{
					var acceleration = Parse();
					if ( !acceleration.ZeroVector ) throw Bad( "scripted pawn acceleration" );
					// During a stationary scripted action the movement host already applies friction and gravity.
					return Nothing;
				}
				if ( controller && destination.Path != null && (destination.Path is "destination" or "focalpoint" || fields.ContainsKey( destination.Path + ".x" )) )
				{
					var sourceVector = VectorValue( Parse() );
					return new( f => { StoreVector( f, destination.Path, sourceVector( f ) ); return 0; } );
				}
				var dest = Writer( destination ); var source = Value( Parse() );
				return new( f => dest( f, source.Read( f ) ) );
			}
			case 0x18: Word(); return Parse(); // short-circuit operand
			case 0x19:
			{
				var owner = Parse(); Word(); Byte();
				if ( actionNames != null ) return ActionMember( Value( owner ) );
				string path = owner.Local >= 0 && parameters.Contains( owner.Local ) && !weapon ? "target" : owner.Path;
				string outer = receiver;
				receiver = path;
				var member = Parse();
				receiver = outer;
				if ( controller && member.ActorCall ) return member;
				if ( path == null || member.Path == null ) throw Bad( "dynamic object context" );
				return new( Path: path + "." + member.Path );
			}
			case 0x1a:
			{
				var index = Parse(); var array = Parse();
				if ( array.Path != "firemode" || index.Index is not (0 or 1) ) throw Bad( "array access" );
				return new( Path: $"firemode[{index.Index}]" );
			}
			case 0x37 when controller:
				var arrayValue = Parse();
				throw Bad( "dynamic array length " + (arrayValue.Path ?? "(expression)") );
			case 0x38: // GlobalFunction bypasses the state override.
				var global = Name(); var globalArgs = Arguments();
				if ( controller && globalArgs.Count == 0 && resolve?.Invoke( "global." + global, null, 0 ) is { } globalFn )
					return new( f => globalFn( f.Values, f.Call ) );
				if ( global != "tick" || globalArgs.Count != 1 ) throw Bad( "global." + global );
				return new( f => f.Call( "global.tick", "" ) );
			case 0x1b: return Call( Name(), null );
			case 0x1c:
			{
				var fn = Object();
				if ( fn.IsNull || fn.ClassName != "Function" ) throw Bad( "invalid function reference" );
				return Call( fn.ObjectName.ToLowerInvariant(), fn );
			}
			case 0x1d: return Constant( Int() );
			case 0x1e: { float n = Float(); if ( !float.IsFinite( n ) ) throw Bad( "float literal" ); return new( f => n ); }
			case 0x23 when controller:
				var vector = new ScriptVector( Float(), Float(), Float() );
				return new( Vector: _ => vector, ZeroVector: vector == ScriptVector.Zero );
			case 0x21:
				string literal = Name();
				return actionNames == null ? new( Name: literal ) : Constant( actionNames.Intern( literal ) );
			case 0x24: case 0x2c: return Constant( Byte() );
			case 0x25: case 0x28: return Constant( 0 );
			case 0x26: case 0x27: return Constant( 1 );
			case 0x17: return Constant( 2 ); // Self is distinct from Instigator and the current attack target.
			case 0x2d: return Parse(); // BoolVariable
			case 0x39:
			{
				int cast = Byte(); var input = Parse();
				if ( controller && cast == 0x39 )
				{
					if ( input.Path == "pawn.rotation" ) return new( Vector: f => new(
						f.Values.GetValueOrDefault( "$forward.x" ), f.Values.GetValueOrDefault( "$forward.y" ), f.Values.GetValueOrDefault( "$forward.z" ) ) );
					if ( MissingReceiver( input.Path ) ) return new( Vector: _ => ScriptVector.UnitX );
				}
				var arg = Value( input );
				return cast switch
				{
					0x3a or 0x3c or 0x3f or 0x40 or 0x41 or 0x42 => arg,
					0x3b or 0x3e or 0x45 or 0x47 => new( f => arg.Read( f ) == 0 ? 0 : 1 ),
					0x44 => new( f => (int)arg.Read( f ) ),
					0x43 or 0x3d => new( f => (byte)(int)arg.Read( f ) ),
					_ => throw Bad( $"cast 0x{cast:X2}" )
				};
			}
			default:
				if ( op >= 0x60 ) return Operator( op < 0x70 ? ((op - 0x60) << 8) | Byte() : op );
				throw Bad( $"opcode 0x{op:X2}" );
		}
	}

	static Expr Constant( int n ) => new( f => n, Index: n );

	bool BoundSequenceObject( string path ) => controller && path is ("currentaction" or "currentanimation" or "sequencescript")
		&& fields.ContainsKey( "$absent." + path );

	// UE skips a None receiver and its arguments. Map-assigned action objects are bound above this fallback.
	bool MissingReceiver( string path )
	{
		if ( !controller || path == null ) return false;
		if ( path is "pawn.weapon" || path.StartsWith( "pawn.weapon.", StringComparison.Ordinal ) ) return true;
		int dot = path.IndexOf( '.' );
		return fields.ContainsKey( "$absent." + (dot < 0 ? path : path[..dot]) );
	}

	Expr Call( string name, UnrealObjectRef? direct )
	{
		var owner = receiver;
		receiver = null;
		var args = Arguments();
		receiver = owner;
		if ( BoundSequenceObject( owner ) && (owner, name) is ("sequencescript", "setactions") or
			("currentaction", "movetogoal" or "getmovetargetfor" or "actioncompleted" or "tickedaction" or "turntogoal" or "stillticking"
				or "waitforplayer" or "completewhentimer" or "completewhentriggered" or "getdistance" or "completeonanim") )
			return new( f => f.Values.GetValueOrDefault( owner ) != 0 ? f.Call( "sequence." + name, "" ) : 0, ActorCall: true );
		if ( MissingReceiver( owner ) ) return new( _ => 0, ActorCall: true );
		if ( controller && owner == "pawn" )
		{
			if ( (name is "setmovementphysics" or "playwaiting" && args.Count == 0) || (name == "stopweaponfiring" && args.Count <= 1) )
				return new( f => f.Call( name, "" ), ActorCall: true );
			if ( name == "setwalking" && args.Count == 1 )
			{
				var walking = Value( args[0] ).Read;
				return new( f => f.Values["pawn.biswalking"] = walking( f ), ActorCall: true );
			}
			if ( name == "reacheddestination" && args.Count == 1 )
			{
				var actor = Value( args[0] ).Read;
				return new( f => { f.Values["$goalactor"] = actor( f ); return f.Call( name, "" ); }, ActorCall: true );
			}
		}
		if ( (controller || actionNames != null) && owner == null && resolve?.Invoke( name, direct, args.Count ) is { } controllerFn )
		{
			var inputs = args.Select( a => Value( a ).Read ).ToArray();
			// An omitted optional parameter starts at zero, even when the caller has a parameter in that slot.
			int slots = actionNames == null ? inputs.Length : 8;
			var keys = Enumerable.Range( 0, slots ).Select( i => i == 0 ? "$argument" : "$argument" + i ).ToArray();
			return new( f =>
			{
				if ( slots == 0 ) return controllerFn( f.Values, f.Call );
				var saved = new float[slots];
				var actual = new float[slots];
				for ( int i = 0; i < inputs.Length; ++i ) actual[i] = inputs[i]( f );
				for ( int i = 0; i < actual.Length; ++i ) { saved[i] = f.Values.GetValueOrDefault( keys[i] ); f.Values[keys[i]] = actual[i]; }
				try { return controllerFn( f.Values, f.Call ); }
				finally { for ( int i = 0; i < saved.Length; ++i ) f.Values[keys[i]] = saved[i]; }
			} );
		}
		if ( actionNames != null ) throw Bad( "unbound action method " + name );
		// A mod helper runs with the same object fields and a fresh local frame. Its argument can
		// only be the current event parameter, so nested calls preserve the actor or fire mode.
		bool forwardsArgument = args.Count == 1 && args[0].Local >= 0 && parameters.Contains( args[0].Local );
		if ( !controller && (args.Count == 0 || forwardsArgument) && resolve?.Invoke( name, direct, args.Count ) is { } script )
			return new( f => script( f.Values, f.Call ) );
		if ( direct is { } native && native.PackageName.Equals( "Engine", StringComparison.OrdinalIgnoreCase )
			&& native.ObjectPath.StartsWith( "Actor.", StringComparison.OrdinalIgnoreCase ) )
		{
			if ( name == "animblendtoalpha" && args.Count == 3 )
			{
				var stage = Value( args[0] ).Read; var alpha = Value( args[1] ).Read; var interval = Value( args[2] ).Read;
				return new( f => { f.Values["$animchannel"] = stage( f ); f.Values["$alpha"] = alpha( f );
					f.Values["$interval"] = interval( f ); return f.Call( "animblendtoalpha", "" ); }, ActorCall: true );
			}
			if ( name == "animblendparams" && args.Count is >= 1 and <= 6 )
			{
				var stage = Value( args[0] ).Read;
				var alpha = Optional( args, 1, 1 ); var fadeIn = Optional( args, 2 ); var fadeOut = Optional( args, 3 );
				var global = Optional( args, 5 );
				string bone = args.Count > 4 && args[4] != Nothing ? args[4].Name : "";
				if ( bone == null && args[4].Path is { } property )
				{
					string prefix = "$name." + property + "=";
					bone = fields.Keys.FirstOrDefault( key => key.StartsWith( prefix, StringComparison.Ordinal ) )?[prefix.Length..];
				}
				if ( bone == null ) throw Bad( "computed blend bone" );
				return new( f => { f.Values["$animchannel"] = stage( f ); f.Values["$alpha"] = alpha( f );
					f.Values["$fadein"] = fadeIn( f ); f.Values["$fadeout"] = fadeOut( f ); f.Values["$globalpose"] = global( f );
					return f.Call( "animblendparams", bone ); }, ActorCall: true );
			}
		}
		if ( direct.HasValue )
		{
			var fn = direct.Value;
			if ( name != hook || fn.PackageName.ToLowerInvariant() is not ("kfmod" or "engine" or "old2k4" or "roengine") )
				throw Bad( "unbound final call " + fn.ObjectPath );
			name = "super." + name;
		}
		string argument = "";
		switch ( name )
		{
			case "super.tick" when args.Count == 1:
			case "super.startfire" when weapon && args.Count == 1:
			case "super.weapontick" when weapon && args.Count == 1:
			case "super.canattack" when !weapon && args.Count == 1:
			case "canattack" when !weapon && hook == "rangedattack" && args.Count == 1:
				if ( args[0].Local < 0 || !parameters.Contains( args[0].Local ) ) throw Bad( "expected event argument" );
				break;
			case "super.allowfire" or "super.getfirespeed" or "super.allowreload" or "super.canzoomnow" when weapon && args.Count == 0:
			case "super.canspeedadjust" or "super.hitcaninterruptaction" when !weapon && args.Count == 0:
				break;
			case "setanimaction" when !weapon && hook == "rangedattack" && args.Count == 1 &&
				args[0].Name is "claw" or "zombiebarf":
				argument = args[0].Name;
				break;
			case "zoomout" or "serverzoomout" when weapon && hook == "weapontick" && args.Count == 1 && args[0].Index.HasValue:
				break;
			default: throw Bad( "call " + name );
		}
		return new( f => f.Call( name, argument ) );
	}

	List<Expr> Arguments()
	{
		var args = new List<Expr>();
		while ( true )
		{
			reader.EnsureRemaining( 1 );
			if ( reader.Buffer[reader.Position] == 0x16 ) { Byte(); return args; }
			if ( args.Count >= 8 ) throw Bad( "argument limit" );
			args.Add( Parse() );
		}
	}

	Func<Frame, float, float> Writer( Expr dest )
	{
		if ( dest.Assign != null ) return dest.Assign;
		if ( dest.Local >= 0 ) return (f, n) => f.Locals[dest.Local] = n;
		if ( dest.Path == null || (actionNames == null && HostField( dest.Path ) ? dest.Path is not ("bshotanim" or "groundspeed") && !(controller && dest.Path is ("focus" or "movetarget" or "target" or "scriptedfocus" or "bfire" or "baltfire" or "pawn.bignoreplayfiring")) : !fields.ContainsKey( dest.Path )) )
			throw Bad( "write to " + dest.Path );
		return (f, n) => f.Values[dest.Path] = n;
	}

	Func<Frame,float> Optional( List<Expr> args, int index, float fallback = 0 )
		=> index < args.Count && args[index] != Nothing ? Value( args[index] ).Read : _ => fallback;

	static void StoreVector( Frame f, string key, ScriptVector v )
	{
		f.Values[key + ".x"] = v.X; f.Values[key + ".y"] = v.Y; f.Values[key + ".z"] = v.Z;
	}

	Func<Frame,ScriptVector> VectorValue( Expr e )
	{
		if ( e.Vector != null ) return e.Vector;
		string key = e.Path;
		if ( key != null && fields.TryGetValue( key + ".x", out float x ) )
		{
			float y = fields[key + ".y"], z = fields[key + ".z"];
			return f => new( f.Values.GetValueOrDefault( key + ".x", x ), f.Values.GetValueOrDefault( key + ".y", y ), f.Values.GetValueOrDefault( key + ".z", z ) );
		}
		if ( key is not ("destination" or "focalpoint" or "pawn.location" or "enemy.location" or "focus.location" or "movetarget.location") )
			throw Bad( "unbound movement vector " + key );
		if ( key.EndsWith( ".location", StringComparison.Ordinal ) )
		{
			string actor = key[..^9];
			return f =>
			{
				f.Call( "actorlocation", actor );
				return new( f.Values.GetValueOrDefault( "$location.x" ), f.Values.GetValueOrDefault( "$location.y" ), f.Values.GetValueOrDefault( "$location.z" ) );
			};
		}
		return f => new( f.Values.GetValueOrDefault( key + ".x" ), f.Values.GetValueOrDefault( key + ".y" ), f.Values.GetValueOrDefault( key + ".z" ) );
	}

	Expr Movement( int op, List<Expr> args )
	{
		string action = op switch { 500 => "moveto", 502 => "movetoward", 508 => "finishrotation", _ => "waitforlanding" };
		if ( op is 508 or 527 )
		{
			if ( args.Count != 0 ) throw Bad( action + " argument count" );
			return new( f => { f.Call( action, "" ); return f.Values["$wait"] = 3; } );
		}
		if ( args.Count < 1 || args.Count > (op == 500 ? 3 : 5) ) throw Bad( action + " argument count" );
		var destination = op == 500 ? VectorValue( args[0] ) : null;
		var target = op == 502 ? Value( args[0] ).Read : null;
		var focus = Optional( args, 1 ); var walk = Optional( args, op == 500 ? 2 : 4 );
		var offset = op == 502 ? Optional( args, 2 ) : null;
		var strafe = op == 502 ? Optional( args, 3 ) : null;
		return new( f =>
		{
			// Evaluate inputs before assigning controller properties. ViewFocus can refer to the old MoveTarget.
			var point = destination?.Invoke( f );
			float actor = target?.Invoke( f ) ?? 0, facing = focus( f ), distance = offset?.Invoke( f ) ?? 0;
			float strafing = strafe?.Invoke( f ) ?? 0, walking = walk( f );
			if ( point.HasValue ) StoreVector( f, "destination", point.Value );
			f.Values["movetarget"] = actor;
			f.Values["focus"] = facing;
			f.Values["$offset"] = distance;
			f.Values["$strafe"] = strafing;
			f.Values["$walk"] = walking;
			f.Call( action, "" );
			return f.Values["$wait"] = 3;
		} );
	}

	Expr Operator( int op )
	{
		var args = Arguments();
		if ( actionNames != null && op is 167 or 246 or 249 or 250 or 251 )
		{
			var inputs = args.Select( a => Value( a ).Read ).ToArray();
			return (op, inputs.Length) switch
			{
				(167, 1) => new( f => { int max = (int)inputs[0]( f ); return max > 0 ? (int)(f.Call( "frand", "" ) * max) : 0; } ),
				(249, 2) => new( f => Math.Min( (int)inputs[0]( f ), (int)inputs[1]( f ) ) ),
				(250, 2) => new( f => Math.Max( (int)inputs[0]( f ), (int)inputs[1]( f ) ) ),
				(246 or 251, 3) => new( f => { float v = inputs[0]( f ), low = inputs[1]( f ), high = inputs[2]( f ); return Math.Min( Math.Max( v, low ), high ); } ),
				_ => throw Bad( "action operator arity" )
			};
		}
		if ( actionNames != null && !(op is 114 or 119 or 129 or 130 or 132 or >= 133 and <= 166 or >= 169 and <= 185 or 195 or 244 or 245 or 254 or 255) )
			throw Bad( $"action native {op}" );
		if ( controller && op is 117 or 118 && args.Count == 1 && args[0].Name is ("tick" or "timer") )
		{
			string probe = "$disabled." + args[0].Name;
			return new( f => f.Values[probe] = op == 117 ? 0 : 1 );
		}
		if ( controller && op == 280 && args.Count == 2 )
		{
			var rate = Value( args[0] ).Read; var loop = Value( args[1] ).Read;
			return new( f => { float seconds = rate( f ); f.Values["$timerrate"] = seconds;
				f.Values["$timerloop"] = loop( f ); f.Values["$timerdue"] = f.Values.GetValueOrDefault( "level.timeseconds" ) + seconds; return 0; } );
		}
		if ( controller && (op == 520 && args.Count == 1 || op == 517 && args.Count is 1 or 2) )
		{
			var goal = Value( args[0] ).Read;
			if ( args.Count == 2 && args[1].Index != 0 ) throw Bad( "weighted path detours" );
			return new( f => { f.Values["$goalactor"] = goal( f ); return f.Call( op == 520 ? "actorreachable" : "findpathtoward", "" ); } );
		}
		if ( op is 113 or 281 )
		{
			if ( controller && op == 113 && args.Count == 2 && args[0] == Nothing && args[1].Name != null )
				return new( f => f.Call( "gotostate", "/" + args[1].Name ) );
			if ( op == 113 && args.Count == 0 ) return new( f => f.Call( "gotostate", "none/begin" ) );
			if ( args.Count is < 1 or > 2 || args[0].Name == null || (args.Count == 2 && args[1].Name == null) )
				throw Bad( "computed state or label" );
			string dest = args[0].Name;
			if ( op == 113 ) transitionTarget?.Invoke( dest );
			if ( op == 281 ) return new( f => f.Call( "isinstate", dest ) );
			string target = dest + "/" + (args.Count == 2 ? args[1].Name : "begin");
			return new( f => f.Call( "gotostate", target ) );
		}
		if ( op == 256 && stateCode && args.Count == 1 )
		{
			var duration = Value( args[0] ).Read;
			return new( f =>
			{
				f.Values["$wake"] = f.Values.GetValueOrDefault( "level.timeseconds" ) + Math.Max( 0f, duration( f ) );
				return f.Values["$wait"] = 1;
			} );
		}
		if ( op is 261 or 282 && args.Count <= 1 && (op == 282 || stateCode) )
		{
			var channel = Optional( args, 0 );
			return new( f =>
			{
				f.Values["$animchannel"] = channel( f );
				if ( op == 282 ) return f.Call( "isanimating", "" );
				f.Values["$waitchannel"] = f.Values["$animchannel"];
				f.Call( "waitanimation", "" );
				return f.Values["$wait"] = 2;
			}, ActorCall: true );
		}
		if ( op is 259 or 260 && args.Count is >= 1 and <= 4 && args[0].Name != null )
		{
			string anim = args[0].Name;
			var rate = Optional( args, 1, 1 ); var tween = Optional( args, 2 ); var channel = Optional( args, 3 );
			return new( f =>
			{
				f.Values["$animrate"] = rate( f );
				f.Values["$animchannel"] = channel( f );
				f.Values["$animtween"] = tween( f );
				return f.Call( op == 259 ? "playanim" : "loopanim", anim );
			}, ActorCall: true );
		}
		if ( controller && stateCode && op is 500 or 502 or 508 or 527 )
			return Movement( op, args );
		if ( controller && op is 212 or 213 or 215 or 216 )
		{
			if ( args.Count != 2 ) throw Bad( "vector operator arity" );
			if ( op is 215 or 216 )
			{
				var left = VectorValue( args[0] ); var right = VectorValue( args[1] );
				return new( Vector: f => op == 215 ? left( f ) + right( f ) : left( f ) - right( f ) );
			}
			var vector = VectorValue( args[op == 212 ? 0 : 1] ); var scalar = Value( args[op == 212 ? 1 : 0] ).Read;
			return new( Vector: f => vector( f ) * scalar( f ) );
		}
		if ( op == 195 && args.Count == 0 ) return new( f => f.Call( "frand", "" ) );
		var a = args.Count > 0 ? Value( args[0] ).Read : null;
		if ( args.Count == 1 && op == 129 ) return new( f => a( f ) == 0f ? 1f : 0f );
		if ( args.Count == 1 && op is >= 137 and <= 140 or >= 163 and <= 166 )
		{
			var write = Writer( args[0] );
			return new( f =>
			{
				float old = a( f );
				int next = (int)old + ((op & 1) == 1 ? 1 : -1);
				write( f, op <= 140 ? (byte)next : next );
				return op is 139 or 140 or 165 or 166 ? old : op <= 140 ? (byte)next : next;
			} );
		}
		if ( args.Count == 1 && op is 143 or 169 ) return new( f => -a( f ) );
		if ( args.Count != 2 ) throw Bad( $"native {op}" );
		var b = Value( args[1] ).Read;
		if ( op is >= 133 and <= 136 or >= 159 and <= 162 or >= 182 and <= 185 )
		{
			var write = Writer( args[0] );
			return new( f =>
			{
				float x = a( f ), y = b( f );
				float value = op switch
				{
					133 or 159 or 182 => x * y,
					134 or 160 or 183 => y == 0 ? 0 : x / y,
					135 or 161 or 184 => x + y,
					_ => x - y
				};
				return write( f, op <= 136 ? (byte)(int)value : op <= 162 ? (int)value : value );
			} );
		}
		return op switch
		{
			130 => new( f => a( f ) != 0 && b( f ) != 0 ? 1 : 0 ),
			132 => new( f => a( f ) != 0 || b( f ) != 0 ? 1 : 0 ),
			114 or 154 or 180 or 254 => new( f => a( f ) == b( f ) ? 1 : 0 ),
			119 or 155 or 181 or 255 => new( f => a( f ) != b( f ) ? 1 : 0 ),
			150 or 176 => new( f => a( f ) < b( f ) ? 1 : 0 ),
			151 or 177 => new( f => a( f ) > b( f ) ? 1 : 0 ),
			152 or 178 => new( f => a( f ) <= b( f ) ? 1 : 0 ),
			153 or 179 => new( f => a( f ) >= b( f ) ? 1 : 0 ),
			144 or 171 => new( f => a( f ) * b( f ) ),
			145 => new( f => { int x = (int)a( f ), y = (int)b( f ); return y == 0 ? 0f : (int)((long)x / y); } ),
			172 => new( f => { float x = a( f ), y = b( f ); return y == 0 ? 0f : x / y; } ),
			146 or 174 => new( f => a( f ) + b( f ) ),
			147 or 175 => new( f => a( f ) - b( f ) ),
			244 => new( f => MathF.Min( a( f ), b( f ) ) ),
			245 => new( f => MathF.Max( a( f ), b( f ) ) ),
			_ => throw Bad( $"native {op}" )
		};
	}
}
