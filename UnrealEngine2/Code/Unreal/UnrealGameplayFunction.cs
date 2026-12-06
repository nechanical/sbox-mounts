using System.IO;
using ScriptVector = System.Numerics.Vector3;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string, float>, System.Func<string, string, float>, float>;

namespace UnrealEngine2.Unreal;

/// <summary>Decodes a KF v128 UFunction once. Jump addresses refer to the expanded VM stream,
/// where compact package references and names occupy four bytes. No package code is loaded as CLR code.</summary>
internal sealed partial class UnrealGameplayFunction
{
	readonly Resolver resolve;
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
		Resolver resolver = null, bool controller = false, Action<string> transitionTarget = null, HashSet<string> childLabels = null )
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

	readonly bool weapon, controller, viewNotify;
	readonly ISet<string> grantedWeapons;
	readonly Action<string> transitionTarget;
	readonly IReadOnlyDictionary<string, float> fields;
	readonly Dictionary<string, int> locals = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<int> parameters = new();
	readonly HashSet<int> objectParameters = new();
	readonly List<(int Address, byte Op, int Target, Expr Value)> instructions = new();
	readonly Dictionary<string,int> parameterOrder = new( StringComparer.OrdinalIgnoreCase );
	string receiver;
	int address, size, tokens, depth;

	sealed record Expr( Func<Frame, float> Read = null, string Path = null, string Name = null, int Local = -1, int? Index = null, Func<Frame, ScriptVector> Vector = null, bool ActorCall = false, bool ZeroVector = false, Func<Frame,float,float> Assign = null );
	internal readonly record struct Frame( Dictionary<string,float> Values, Func<string,string,float> Call, float[] Locals, Execution Execution );
	static readonly Expr Nothing = new( f => 0f );
	static readonly Expr Omitted = new( f => 0f );

	internal static Func<Dictionary<string,float>,Func<string,string,float>,float> Decode(
		UnrealPackage pkg, UnrealExport function, bool weapon, IReadOnlyDictionary<string,float> fields,
		Resolver resolve = null, bool controller = false, Action<string> transitionTarget = null )
		=> new UnrealGameplayFunction( pkg, function, weapon, fields, resolve, controller, transitionTarget ).Build();

	internal UnrealGameplayFunction( UnrealPackage package, UnrealExport fn, bool isWeapon, IReadOnlyDictionary<string,float> initial, Resolver linker, bool isController, Action<string> onTransition, ActionNames names = null, bool viewNotify = false, ISet<string> grantedWeapons = null )
	{
		this.viewNotify = viewNotify;
		this.grantedWeapons = grantedWeapons;
		pkg = package;
		functionOwner = fn.Index + 1;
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
		if ( !stateCode )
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
					if ( parameterOrder.Count >= 8 ) throw Bad( "parameter limit" );
					parameterOrder.Add( property.FullName, parameterOrder.Count );
					formals.Add( new Parameter( property.ClassName, (flags & 0x10) != 0, (flags & 0x100) != 0 ) );
				}
			}
		}
		reader.Skip( 12 ); // StructFlags, source line and offset
		size = reader.ReadInt32();
		if ( size is < 0 or > 32768 ) throw Bad( "script size" );
		Method = new LinkedMethod( formals.ToArray() );
	}

	InvalidDataException Bad( string reason ) => new( $"{hook} +{address}: {reason}" );
	byte Byte() { address++; return reader.ReadByte(); }
	int Word() { address += 2; return reader.ReadUInt16(); }
	int Ref() { address += 4; return reader.ReadCompactIndex(); }
	int Int() { address += 4; return reader.ReadInt32(); }
	float Float() { address += 4; return reader.ReadFloat(); }
	string Name() => pkg.GetName( Ref() ).ToLowerInvariant();
	UnrealObjectRef Object() => pkg.ResolveRef( Ref() );

	internal ScriptFunction Build()
	{
		if ( size == 0 ) throw Bad( "no scripted body" );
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
		if ( !stateCode )
		{
			reader.Skip( 3 ); // iNative and operator precedence
			if ( (reader.ReadUInt32() & 0x400) != 0 ) throw Bad( "native method requires an engine binding" );
		}
		for ( int i = 0; i < instructions.Count; i++ )
		{
			var ins = instructions[i];
			if ( ins.Target < 0 ) continue;
			if ( !starts.TryGetValue( ins.Target, out var index ) ) throw Bad( "unaligned jump" );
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
			if ( !parameterOrder.TryGetValue( p.Key, out int order ) ) throw Bad( "unresolved parameter " + p.Key );
			return (Slot: p.Value, Order: order);
		} ).ToArray();
		var outputs = args.Where( a => formals[a.Order].Output ).ToArray();
		Method.Run = (parent, actual) =>
		{
			var frame = parent with { Locals = slots == 0 ? Array.Empty<float>() : new float[slots] };
			var values = frame.Values;
			var call = frame.Call;
			foreach ( var arg in args ) frame.Locals[arg.Slot] = actual[arg.Order];
			int pc = stateCode ? (int)values.GetValueOrDefault( "$pc", -1 ) : 0;
			float generation = values.GetValueOrDefault( "$generation" );
			float result = 0;
			while ( pc >= 0 && pc < program.Length )
			{
				var ins = program[pc++];
				if ( --frame.Execution.Remaining < 0 ) throw new ExecutionLimit( hook, ins.Address );
				if ( ins.Op is 0x47 or 0x08 or 0x0c )
				{
					if ( stateCode ) values["$pc"] = -1;
					break;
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
				if ( ins.Op == 0x04 )
				{
					result = v;
					break;
				}
				if ( ins.Op == 0x06 || (ins.Op == 0x07 && v == 0f) ) pc = ins.Target;
			}
			foreach ( var output in outputs ) actual[output.Order] = frame.Locals[output.Slot];
			return result;
		};
		return AsHook;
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
		if ( grantedWeapons != null && e.Path != null ) throw Bad( "unbound player rule field " + e.Path );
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
				if ( variable.LocalExport is not { } prop || prop.PackageIndex != functionOwner || variable.ClassName is not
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
						parameters.Add( index );
						if ( variable.ClassName == "ObjectProperty" ) objectParameters.Add( index );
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
			case 0x0b: return Omitted;
			case 0x2a: return Nothing;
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
				string path = objectParameters.Contains( owner.Local ) && !weapon ? "target" : owner.Path;
				string outer = receiver;
				receiver = path;
				var member = Parse();
				receiver = outer;
				if ( grantedWeapons != null && member.ActorCall && objectParameters.Contains( owner.Local ) )
					return new( f => f.Locals[owner.Local] == 1 ? member.Read( f ) : 0 );
				if ( controller && member.ActorCall ) return member;
				if ( path == null || member.Path == null ) throw Bad( "dynamic object context" );
				if ( !controller && !weapon && objectParameters.Contains( owner.Local ) )
				{
					var target = Value( new Expr( Path: "target." + member.Path ) ).Read;
					var self = Value( new Expr( Path: member.Path ) ).Read;
					return new( f => f.Locals[owner.Local] switch { 1 => target( f ), 2 => self( f ), _ => 0 } );
				}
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
			case 0x38 when !viewNotify && grantedWeapons == null: // GlobalFunction bypasses the state override.
				var global = Name(); var globalArgs = Arguments();
				// The state host dispatches global Tick to the bound class event or its retail implementation.
				if ( global == "tick" && globalArgs.Count == 1 ) return new( f => f.Call( "global.tick", "" ) );
				if ( resolve?.Invoke( "global." + global, null ) is { } globalFn )
					return InvokeScript( globalFn, globalArgs );
				throw Bad( "global." + global );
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
			case 0x1f when grantedWeapons != null:
			{
				var text = new System.Text.StringBuilder();
				for ( byte c = Byte(); c != 0; c = Byte() )
				{
					if ( text.Length >= 256 ) throw Bad( "class name too long" );
					text.Append( (char)c );
				}
				return new( Name: text.ToString() );
			}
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
		if ( grantedWeapons != null )
		{
			if ( owner == "target" && name == "giveweapon" && args.Count == 1 && !string.IsNullOrWhiteSpace( args[0].Name ) &&
				(direct == null || direct is { PackageName: "Engine", ObjectPath: "Pawn.GiveWeapon" }) )
			{
				string weaponClass = args[0].Name;
				grantedWeapons.Add( weaponClass );
				return new( f => f.Call( "giveweapon", weaponClass ), ActorCall: true );
			}
			if ( owner == null && direct is { PackageName: "Engine", ObjectPath: "Mutator.ModifyPlayer" } && args.Count == 1 )
			{
				var pawn = Value( args[0] ).Read;
				return new( f => pawn( f ) == 1 ? f.Call( "nextmutator", "" ) : 0 );
			}
			if ( owner == null && resolve?.Invoke( name, direct ) is { } helper ) return InvokeScript( helper, args );
			throw Bad( "unbound mutator method " + name );
		}
		if ( viewNotify )
		{
			if ( owner != null ) throw Bad( "animation callback receiver " + owner );
			if ( resolve?.Invoke( name, direct ) is { } helper ) return InvokeScript( helper, args );
			if ( name == "ammoamount" && args.Count == 1 && (direct == null || direct.Value.PackageName == "Engine" && direct.Value.ObjectPath == "Weapon.AmmoAmount") )
			{
				var mode = Value( args[0] ).Read;
				return new( f => (int)mode( f ) switch { 0 => f.Values["$ammo0"], 1 => f.Values["$ammo1"], _ => 0 } );
			}
			if ( direct is { PackageName: "Engine", ObjectPath: "Actor.SetBoneScale" } && args.Count is >= 1 and <= 3 )
			{
				var slot = Value( args[0] ).Read;
				var scale = Optional( args, 1, 1 );
				string bone = args.Count == 3 ? args[2].Name : "";
				if ( bone == null ) throw Bad( "computed bone name" );
				return new( f =>
				{
					float index = slot( f ), size = scale( f );
					f.Values["$boneslot"] = index; f.Values["$bonescale"] = size;
					return f.Call( "setbonescale", bone );
				} );
			}
			throw Bad( "unbound animation callback method " + name );
		}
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
		// Scope changes from WeaponTick already have a gameplay host binding.
		if ( owner == null && direct == null && weapon && hook == "weapontick" &&
			name is ("zoomout" or "serverzoomout") && args.Count == 1 && args[0].Index.HasValue )
			return new( f => f.Call( name, "" ) );
		if ( owner == null && resolve?.Invoke( name, direct ) is { } method )
			return InvokeScript( method, args );
		if ( actionNames != null ) throw Bad( "unbound action method " + name );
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
				string bone = args.Count > 4 && args[4] != Omitted ? args[4].Name : "";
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
		if ( grantedWeapons != null && dest.Local < 0 ) throw Bad( "mutator write outside local frame" );
		if ( viewNotify && dest.Local < 0 ) throw Bad( "animation callback write outside local frame" );
		if ( dest.Assign != null ) return dest.Assign;
		if ( dest.Local >= 0 ) return (f, n) => f.Locals[dest.Local] = n;
		if ( dest.Path == null || (actionNames == null && HostField( dest.Path ) ? dest.Path is not ("bshotanim" or "groundspeed") && !(controller && dest.Path is ("focus" or "movetarget" or "target" or "scriptedfocus" or "bfire" or "baltfire" or "pawn.bignoreplayfiring")) : !fields.ContainsKey( dest.Path )) )
			throw Bad( "write to " + dest.Path );
		return (f, n) => f.Values[dest.Path] = n;
	}

	Func<Frame,float> Optional( List<Expr> args, int index, float fallback = 0 )
		=> index < args.Count && args[index] != Omitted ? Value( args[index] ).Read : _ => fallback;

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
		if ( op is 167 or 246 or 249 or 250 or 251 )
		{
			var inputs = args.Select( a => Value( a ).Read ).ToArray();
			return (op, inputs.Length) switch
			{
				(167, 1) => new( f => { int max = (int)inputs[0]( f ); return max > 0 ? (int)(f.Call( "frand", "" ) * max) : 0; } ),
				(249, 2) => new( f => Math.Min( (int)inputs[0]( f ), (int)inputs[1]( f ) ) ),
				(250, 2) => new( f => Math.Max( (int)inputs[0]( f ), (int)inputs[1]( f ) ) ),
				(246 or 251, 3) => new( f => { float v = inputs[0]( f ), low = inputs[1]( f ), high = inputs[2]( f ); return Math.Min( Math.Max( v, low ), high ); } ),
				_ => throw Bad( "operator arity" )
			};
		}
		if ( (actionNames != null || viewNotify || grantedWeapons != null) && !(op is 114 or 119 or 129 or 130 or 132 or >= 133 and <= 166 or >= 169 and <= 185 or 195 or 244 or 245 or 254 or 255) )
			throw Bad( $"unbound native {op}" );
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
			if ( controller && op == 113 && args.Count == 2 && args[0] == Omitted && args[1].Name != null )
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
