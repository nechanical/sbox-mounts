using System;
using System.Collections.Generic;
using System.Linq;
using NumVec3 = System.Numerics.Vector3;
using System.Text;

namespace UnrealEngine2.Unreal.Vm;

/// <summary>Execution frame for a single UnrealScript function or state body invocation.</summary>
public sealed class UeFrame
{
	public UeScriptVm Vm { get; }
	public UeObject Self { get; }
	public UeClass ClassContext { get; set; }
	public Dictionary<string, UeValue> Locals { get; } = new( StringComparer.OrdinalIgnoreCase );
	public UeObject Receiver { get; set; }

	// Control-flow stacks for Switch/Case and ForEach iterators
	internal Stack<UeValue> SwitchStack { get; } = new();
	internal Stack<UeIteratorState> Iterators { get; } = new();

	// Pending iterator output set by an iterator native call right before EX_Iterator reads it
	internal UeIteratorState PendingIterator { get; set; }

	public UeFrame( UeScriptVm vm, UeObject self )
	{
		Vm = vm;
		Self = self;
		Receiver = self;
	}
}

internal sealed class UeIteratorState
{
	public List<UeObject> Items { get; init; }
	public UeSlot TargetSlot { get; init; }
	public int Index { get; set; }
	public int BodyPc { get; init; }
	public int EndPc { get; init; }
}

internal delegate UeSlot UeExpr( UeFrame frame );

internal readonly record struct UeInstruction( int Address, byte Op, int Target, UeExpr Expr, UeExpr AuxExpr = null );

/// <summary>Decoded, ready-to-execute bytecode body for a UFunction or UState.</summary>
internal sealed class UeCompiledBody
{
	public string DebugName { get; init; }
	public bool IsState { get; init; }
	public UeInstruction[] Instructions { get; init; }
	public Dictionary<string, int> Labels { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public HashSet<string> ReferencedClasses { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public HashSet<string> SpawnedClasses { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public HashSet<string> GrantedWeapons { get; init; } = new( StringComparer.OrdinalIgnoreCase );
}

/// <summary>
/// General-purpose UE2 (KF1 v128 / licensee 29) UnrealScript bytecode decoder and interpreter.
/// </summary>
internal sealed class UeScriptCompiler
{
	readonly UnrealPackage _pkg;
	readonly UnrealExport _export;
	readonly UnrealReader _reader;
	readonly bool _isState;
	readonly string _debugName;
	readonly List<UeInstruction> _instructions = new();
	readonly Dictionary<string, int> _labels = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _referencedClasses = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _spawnedClasses = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _grantedWeapons = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<UeExpr, string> _classLiteralHints = new();
	readonly Dictionary<UeExpr, string> _stringLiteralHints = new();

	int _address, _size, _depth, _tokens;

	const int MaxScriptSize = 65536;
	const int MaxInstructions = 4096;
	const int MaxTokens = 16384;
	const int MaxDepth = 64;

	UeScriptCompiler( UnrealPackage pkg, UnrealExport export, bool isState )
	{
		_pkg = pkg;
		_export = export;
		_isState = isState;
		_debugName = $"{pkg.PackageName}.{export.FullName}";
		_reader = pkg.CreateExportReader( export );
		pkg.ReadObjectHeader( _reader, export );
		if ( pkg.Version != 128 || pkg.LicenseeVersion != 29 )
			throw Bad( $"unsupported package version {pkg.Version}/{pkg.LicenseeVersion}" );
		for ( int i = 0; i < 3; i++ ) _reader.ReadCompactIndex(); // Super, Next, ScriptText
		_reader.ReadCompactIndex(); // Children
		_reader.ReadCompactIndex(); // FriendlyName
		_reader.Skip( 12 ); // StructFlags, Line, TextPos
		_size = _reader.ReadInt32();
		if ( _size < 0 || _size > MaxScriptSize )
			throw Bad( $"invalid script size {_size}" );
	}

	public static UeCompiledBody CompileFunction( UeFunction fn )
	{
		if ( fn.Compiled != null ) return fn.Compiled;
		if ( fn.Export == null || fn.Package == null ) return null;
		var compiler = new UeScriptCompiler( fn.Package, fn.Export, isState: false );
		var body = compiler.Build( out ushort nativeIdx, out uint funcFlags );
		fn.NativeIndex = nativeIdx;
		fn.FunctionFlags = funcFlags;
		fn.IsNative = (funcFlags & 0x400u) != 0 || nativeIdx != 0;
		fn.Compiled = body;
		return body;
	}

	public static UeCompiledBody CompileState( UeState st )
	{
		if ( st.Compiled != null ) return st.Compiled;
		if ( st.Export == null || st.Package == null ) return null;
		var compiler = new UeScriptCompiler( st.Package, st.Export, isState: true );
		var body = compiler.Build( out _, out _ );
		st.Compiled = body;
		return body;
	}

	UeScriptException Bad( string reason ) => new( $"{_debugName} +{_address}: {reason}" );
	byte Byte() { _address++; return _reader.ReadByte(); }
	int Word() { _address += 2; return _reader.ReadUInt16(); }
	int Ref() { _address += 4; return _reader.ReadCompactIndex(); }
	int Int() { _address += 4; return _reader.ReadInt32(); }
	float Float() { _address += 4; return _reader.ReadFloat(); }
	string Name() => _pkg.GetName( Ref() );
	UnrealObjectRef ObjectRef() => _pkg.ResolveRef( Ref() );

	UeCompiledBody Build( out ushort nativeIndex, out uint functionFlags )
	{
		nativeIndex = 0;
		functionFlags = 0;
		if ( _size == 0 )
		{
			if ( !_isState && _reader.Remaining >= 7 )
			{
				nativeIndex = _reader.ReadUInt16();
				_reader.ReadByte();
				functionFlags = _reader.ReadUInt32();
			}
			return new UeCompiledBody { DebugName = _debugName, IsState = _isState, Instructions = [] };
		}

		var starts = new Dictionary<int, int>();
		while ( _address < _size )
		{
			int start = _address;
			int target = -1;
			starts[start] = _instructions.Count;
			byte op = Byte();
			UeExpr expr = null;
			UeExpr aux = null;

			switch ( op )
			{
				case 0x47: // EndOfScript
					break;
				case 0x08: // Stop (state)
					break;
				case 0x0C: // LabelTable
					while ( true )
					{
						string label = Name();
						int offset = Int();
						if ( label.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) break;
						_labels[label] = offset;
						if ( _labels.Count > 512 ) throw Bad( "label table limit" );
					}
					break;
				case 0x0D: // GotoLabel
					expr = ParseExpr();
					break;
				case 0x04: // Return
					expr = ParseExpr();
					break;
				case 0x05: // Switch
					Byte(); // bSize
					expr = ParseExpr();
					break;
				case 0x0A: // Case
					target = Word();
					if ( target != 0xFFFF ) expr = ParseExpr();
					break;
				case 0x06: // Jump
					target = Word();
					break;
				case 0x07: // JumpIfNot
					target = Word();
					expr = ParseExpr();
					break;
				case 0x09: // Assert
					Word(); // line
					expr = ParseExpr();
					break;
				case 0x2F: // Iterator
					expr = ParseExpr();
					target = Word(); // endOffset after IteratorPop
					break;
				case 0x30: // IteratorPop
				case 0x31: // IteratorNext
					break;
				case 0x42: // DebugInfo
					Int(); Int(); Int(); Byte();
					break;
				default:
					expr = ParseToken( op );
					break;
			}

			if ( _instructions.Count >= MaxInstructions ) throw Bad( "instruction limit" );
			_instructions.Add( new UeInstruction( start, op, target, expr, aux ) );
		}

		if ( _address != _size ) throw Bad( $"script boundary mismatch ({_address} != {_size})" );
		if ( !_isState && _reader.Remaining >= 7 )
		{
			nativeIndex = _reader.ReadUInt16();
			_reader.ReadByte();
			functionFlags = _reader.ReadUInt32();
		}

		// Patch bytecode offsets to instruction indices.
		for ( int i = 0; i < _instructions.Count; i++ )
		{
			var ins = _instructions[i];
			if ( ins.Target < 0 || (ins.Op == 0x0A && ins.Target == 0xFFFF) ) continue;
			if ( !starts.TryGetValue( ins.Target, out int idx ) )
				throw Bad( $"unaligned jump target {ins.Target} at op 0x{ins.Op:X2}" );
			_instructions[i] = ins with { Target = idx };
		}

		foreach ( var (label, offset) in _labels.ToArray() )
		{
			if ( starts.TryGetValue( offset, out int pc ) )
				_labels[label] = pc;
			else
				_labels.Remove( label );
		}

		return new UeCompiledBody
		{
			DebugName = _debugName,
			IsState = _isState,
			Instructions = _instructions.ToArray(),
			Labels = _labels,
			ReferencedClasses = _referencedClasses,
			SpawnedClasses = _spawnedClasses,
			GrantedWeapons = _grantedWeapons
		};
	}

	UeExpr ParseExpr() => ParseToken( Byte() );

	UeExpr[] ParseArgs()
	{
		var args = new List<UeExpr>();
		while ( _address < _size && _reader.Remaining > 0 && _reader.Buffer[_reader.Position] != 0x16 )
		{
			if ( args.Count >= 16 ) throw Bad( "too many function arguments" );
			args.Add( ParseExpr() );
		}
		if ( _address < _size ) Byte(); // consume 0x16 EndFunctionParms
		return args.ToArray();
	}

	UeExpr ParseToken( byte op )
	{
		if ( ++_depth > MaxDepth || ++_tokens > MaxTokens )
			throw Bad( "expression complexity limit" );
		try { return ReadToken( op ); }
		finally { _depth--; }
	}

	UeExpr ReadToken( byte op )
	{
		switch ( op )
		{
			case 0x00: // LocalVariable
			{
				var prop = ObjectRef();
				string name = prop.ObjectName;
				return f =>
				{
					var val = f.Locals.TryGetValue( name, out var existing ) ? existing : UeValue.Null;
					return new UeSlot( val, v => f.Locals[name] = v );
				};
			}
			case 0x01: // InstanceVariable
			{
				var prop = ObjectRef();
				string name = prop.ObjectName;
				return f =>
				{
					if ( f.ClassContext != null )
					{
						var cls = f.ClassContext;
						var val = cls.Defaults.TryGetValue( name, out var d ) ? d : UeValue.Null;
						return new UeSlot( val, v => cls.Defaults[name] = v );
					}
					if ( f.Receiver == null ) return default;
					return f.Receiver.GetFieldSlot( name );
				};
			}
			case 0x02: // DefaultVariable
			{
				var prop = ObjectRef();
				string name = prop.ObjectName;
				return f =>
				{
					var cls = f.ClassContext ?? f.Receiver?.Class;
					if ( cls == null ) return default;
					var val = cls.Defaults.TryGetValue( name, out var d ) ? d : UeValue.Null;
					return new UeSlot( val, v => cls.Defaults[name] = v );
				};
			}
			case 0x0B: // Nothing (omitted optional arg)
			case 0x15: // EndParmValue
			case 0x2A: // NoObject
				return _ => new UeSlot( UeValue.Null );

			case 0x0E: // EatString
			{
				var inner = ParseExpr();
				return f => { inner( f ); return new UeSlot( UeValue.Null ); };
			}
			case 0x0F: // Let
			case 0x14: // LetBool
			case 0x45: // LetDelegate
			{
				var dest = ParseExpr();
				var src = ParseExpr();
				return f =>
				{
					var target = dest( f );
					var val = src( f ).Value;
					var copy = val.DeepCopy( ref f.Vm.Budget );
					return new UeSlot( target.Write( copy ) );
				};
			}
			case 0x10: // DynArrayElement
			case 0x1A: // ArrayElement
			{
				var indexExpr = ParseExpr();
				var arrayExpr = ParseExpr();
				return f =>
				{
					int idx = indexExpr( f ).Value.AsInt();
					var arrSlot = arrayExpr( f );
					var arr = arrSlot.Value.AsArray;
					if ( arr == null )
					{
						arr = new UeArray();
						arrSlot.Write( UeValue.FromArray( arr ) );
					}
					return new UeSlot( arr.Get( idx ), v =>
					{
						f.Vm.ChargeWork( Math.Max( 0, idx + 1 - arr.Count ) );
						arr.Set( idx, v );
					} );
				};
			}
			case 0x11: // New(outer, name, flags, class)
			{
				var outerExpr = ParseExpr();
				var nameExpr = ParseExpr();
				var flagsExpr = ParseExpr();
				var classExpr = ParseExpr();
				return f =>
				{
					var outer = outerExpr( f ).Value.AsObject;
					var objName = nameExpr( f ).Value.AsString();
					flagsExpr( f );
					var cls = classExpr( f ).Value.AsClass;
					if ( cls == null ) return new UeSlot( UeValue.Null );
					var obj = f.Vm.CreateObject( cls, string.IsNullOrEmpty( objName ) ? null : objName, outer );
					return new UeSlot( UeValue.FromObject( obj ) );
				};
			}
			case 0x12: // ClassContext
			{
				var classExpr = ParseExpr();
				Word(); // skipSize
				Byte(); // rSize
				var memberExpr = ParseExpr();
				return f =>
				{
					var cls = classExpr( f ).Value.AsClass;
					if ( cls == null ) return new UeSlot( UeValue.Null );
					var prevClass = f.ClassContext;
					var prevRecv = f.Receiver;
					f.ClassContext = cls;
					f.Receiver = null;
					try { return memberExpr( f ); }
					finally { f.ClassContext = prevClass; f.Receiver = prevRecv; }
				};
			}
			case 0x13: // MetaCast
			{
				var targetRef = ObjectRef();
				var valExpr = ParseExpr();
				string targetName = targetRef.ObjectName;
				return f =>
				{
					var cls = valExpr( f ).Value.AsClass;
					return new UeSlot( cls != null && cls.IsA( targetName ) ? UeValue.FromClass( cls ) : UeValue.Null );
				};
			}
			case 0x17: // Self
				return f => new UeSlot( UeValue.FromObject( f.Self ) );

			case 0x18: // Skip (short-circuit operand)
			{
				Word(); // skipSize
				return ParseExpr();
			}
			case 0x19: // Context (obj.Member)
			{
				var ownerExpr = ParseExpr();
				Word(); // skipSize
				Byte(); // rSize
				var memberExpr = ParseExpr();
				return f =>
				{
					var ownerVal = ownerExpr( f ).Value;
					var owner = ownerVal.AsObject;
					if ( owner == null && ownerVal.Kind == UeValueKind.Class && ownerVal.AsClass is { } cls )
					{
						var pkgObj = new UeObject( null, cls.PackageName );
						owner = new UeObject( cls, cls.ObjectName, pkgObj );
					}
					if ( owner == null ) return new UeSlot( UeValue.Null );
					var prevRecv = f.Receiver;
					var prevClass = f.ClassContext;
					f.Receiver = owner;
					f.ClassContext = null;
					try { return memberExpr( f ); }
					finally { f.Receiver = prevRecv; f.ClassContext = prevClass; }
				};
			}
			case 0x1B: // VirtualFunction
			{
				string name = Name();
				var args = ParseArgs();
				RecordCallHints( name, args );
				return f => CallMethod( f, name, directRef: null, isGlobal: false, args );
			}
			case 0x1C: // FinalFunction
			{
				var target = ObjectRef();
				var args = ParseArgs();
				RecordCallHints( target.ObjectName, args );
				return f => CallMethod( f, target.ObjectName, directRef: target, isGlobal: false, args );
			}
			case 0x38: // GlobalFunction
			{
				string name = Name();
				var args = ParseArgs();
				RecordCallHints( name, args );
				return f => CallMethod( f, name, directRef: null, isGlobal: true, args );
			}
			case 0x1D: // IntConst
			{
				int val = Int();
				return _ => new UeSlot( UeValue.FromInt( val ) );
			}
			case 0x1E: // FloatConst
			{
				float val = Float();
				return _ => new UeSlot( UeValue.FromFloat( val ) );
			}
			case 0x1F: // StringConst
			{
				var sb = new StringBuilder();
				for ( byte ch = Byte(); ch != 0; ch = Byte() )
				{
					if ( sb.Length >= 8192 ) throw Bad( "string literal too long" );
					sb.Append( (char)ch );
				}
				string s = sb.ToString();
				UeExpr expr = _ => new UeSlot( UeValue.FromString( s ) );
				_stringLiteralHints[expr] = s;
				return expr;
			}
			case 0x34: // UnicodeStringConst
			{
				var sb = new StringBuilder();
				while ( true )
				{
					int ch = Word();
					if ( ch == 0 ) break;
					if ( sb.Length >= 8192 ) throw Bad( "unicode string literal too long" );
					sb.Append( (char)ch );
				}
				string s = sb.ToString();
				UeExpr expr = _ => new UeSlot( UeValue.FromString( s ) );
				_stringLiteralHints[expr] = s;
				return expr;
			}
			case 0x20: // ObjectConst
			{
				var objRef = ObjectRef();
				string qualified = string.IsNullOrEmpty( objRef.PackageName )
					? objRef.ObjectPath
					: $"{objRef.PackageName}.{objRef.ObjectPath}";
				if ( objRef.ClassName == "Class" )
				{
					_referencedClasses.Add( qualified );
					UeExpr expr = f =>
					{
						var cls = f.Vm.Loader.ResolveClass( _pkg, objRef )
							?? f.Vm.Loader.EnsureSyntheticClass( objRef.PackageName, objRef.ObjectName, null );
						return new UeSlot( UeValue.FromClass( cls ) );
					};
					_classLiteralHints[expr] = qualified;
					return expr;
				}
				return _ => new UeSlot( UeValue.FromString( qualified ) );
			}
			case 0x21: // NameConst
			{
				string name = Name();
				return _ => new UeSlot( UeValue.FromName( name ) );
			}
			case 0x22: // RotationConst
			{
				var rot = new UeRotator( Int(), Int(), Int() );
				return _ => new UeSlot( UeValue.FromRotator( rot ) );
			}
			case 0x23: // VectorConst
			{
				var vec = new NumVec3( Float(), Float(), Float() );
				return _ => new UeSlot( UeValue.FromVector( vec ) );
			}
			case 0x24: // ByteConst
			{
				byte b = Byte();
				return _ => new UeSlot( UeValue.FromByte( b ) );
			}
			case 0x25: return _ => new UeSlot( UeValue.Zero );
			case 0x26: return _ => new UeSlot( UeValue.One );
			case 0x27: return _ => new UeSlot( UeValue.True );
			case 0x28: return _ => new UeSlot( UeValue.False );
			case 0x29: // NativeParm
			{
				var prop = ObjectRef();
				string name = prop.ObjectName;
				return f => new UeSlot( f.Locals.TryGetValue( name, out var v ) ? v : UeValue.Null, v => f.Locals[name] = v );
			}
			case 0x2C: // IntConstByte
			{
				int b = Byte();
				return _ => new UeSlot( UeValue.FromInt( b ) );
			}
			case 0x2D: // BoolVariable
				return ParseExpr();

			case 0x2E: // DynamicCast
			{
				var typeRef = ObjectRef();
				var expr = ParseExpr();
				string targetName = typeRef.ObjectName;
				return f =>
				{
					var val = expr( f ).Value;
					if ( val.Kind == UeValueKind.Class && (targetName.Equals( "Class", StringComparison.OrdinalIgnoreCase ) || targetName.Equals( "Object", StringComparison.OrdinalIgnoreCase )) )
						return new UeSlot( val );
					var obj = val.AsObject;
					if ( obj != null && obj.IsA( targetName ) ) return new UeSlot( val );
					return new UeSlot( UeValue.Null );
				};
			}
			case 0x32: // StructCmpEq
			case 0x33: // StructCmpNe
			{
				ObjectRef(); // struct type
				var a = ParseExpr();
				var b = ParseExpr();
				bool invert = op == 0x33;
				return f =>
				{
					bool eq = a( f ).Value.EqualsUe( b( f ).Value );
					return new UeSlot( UeValue.FromBool( invert ? !eq : eq ) );
				};
			}
			case 0x36: // StructMember
			{
				var fieldRef = ObjectRef();
				string fieldName = fieldRef.ObjectName;
				var ownerExpr = ParseExpr();
				return f => ReadStructMember( f, ownerExpr, fieldName );
			}
			case 0x37: // DynArrayLength
			{
				var arrayExpr = ParseExpr();
				return f =>
				{
					var arrSlot = arrayExpr( f );
					var arr = arrSlot.Value.AsArray;
					if ( arr == null )
					{
						arr = new UeArray();
						arrSlot.Write( UeValue.FromArray( arr ) );
					}
					return new UeSlot( UeValue.FromInt( arr.Count ), v =>
					{
						int length = v.AsInt();
						f.Vm.ChargeWork( Math.Abs( Math.Clamp( length, 0, UeArray.MaxLength ) - arr.Count ) );
						arr.Resize( length );
					} );
				};
			}
			case 0x39: // PrimitiveCast
			{
				byte castType = Byte();
				var inner = ParseExpr();
				return f => new UeSlot( PerformPrimitiveCast( castType, inner( f ).Value ) );
			}
			case 0x40: // DynArrayInsert
			{
				var arrayExpr = ParseExpr();
				var indexExpr = ParseExpr();
				var countExpr = ParseExpr();
				return f =>
				{
					var arrSlot = arrayExpr( f );
					var arr = arrSlot.Value.AsArray;
					if ( arr == null ) { arr = new UeArray(); arrSlot.Write( UeValue.FromArray( arr ) ); }
					int index = indexExpr( f ).Value.AsInt();
					int count = countExpr( f ).Value.AsInt();
					f.Vm.ChargeWork( arr.Count + Math.Clamp( count, 0, UeArray.MaxLength ) );
					arr.Insert( index, count );
					return new UeSlot( UeValue.Null );
				};
			}
			case 0x41: // DynArrayRemove
			{
				var arrayExpr = ParseExpr();
				var indexExpr = ParseExpr();
				var countExpr = ParseExpr();
				return f =>
				{
					var arr = arrayExpr( f ).Value.AsArray;
					if ( arr != null )
					{
						int index = indexExpr( f ).Value.AsInt();
						int count = countExpr( f ).Value.AsInt();
						f.Vm.ChargeWork( arr.Count );
						arr.Remove( index, count );
					}
					return new UeSlot( UeValue.Null );
				};
			}
			case 0x43: // DelegateFunction
			{
				Byte(); // isLocal
				ObjectRef(); // delegate prop
				string fnName = Name();
				var args = ParseArgs();
				return f => CallMethod( f, fnName, directRef: null, isGlobal: false, args );
			}
			case 0x44: // DelegateProperty
			{
				string fnName = Name();
				ObjectRef();
				return _ => new UeSlot( UeValue.FromName( fnName ) );
			}
			default:
			{
				if ( op < 0x60 ) throw Bad( $"unsupported opcode 0x{op:X2}" );
				int native = op < 0x70 ? ((op - 0x60) << 8) | Byte() : op;
				var args = ParseArgs();
				if ( native == 278 && args.Length > 0 && _classLiteralHints.TryGetValue( args[0], out var spawned ) )
					_spawnedClasses.Add( spawned );
				return f => UeScriptNatives.InvokeNative( f, native, args );
			}
		}
	}

	void RecordCallHints( string name, UeExpr[] args )
	{
		if ( name.Equals( "GiveWeapon", StringComparison.OrdinalIgnoreCase ) && args.Length >= 1
			&& _stringLiteralHints.TryGetValue( args[0], out var weaponClass ) )
		{
			_grantedWeapons.Add( weaponClass );
		}
	}

	static UeSlot ReadStructMember( UeFrame f, UeExpr ownerExpr, string fieldName )
	{
		var ownerSlot = ownerExpr( f );
		var val = ownerSlot.Value;
		if ( val.Kind == UeValueKind.Vector )
		{
			var v = val.VecVal;
			return fieldName.ToLowerInvariant() switch
			{
				"x" => new UeSlot( UeValue.FromFloat( v.X ), n => ownerSlot.Write( UeValue.FromVector( new NumVec3( n.AsFloat(), v.Y, v.Z ) ) ) ),
				"y" => new UeSlot( UeValue.FromFloat( v.Y ), n => ownerSlot.Write( UeValue.FromVector( new NumVec3( v.X, n.AsFloat(), v.Z ) ) ) ),
				"z" => new UeSlot( UeValue.FromFloat( v.Z ), n => ownerSlot.Write( UeValue.FromVector( new NumVec3( v.X, v.Y, n.AsFloat() ) ) ) ),
				_ => default
			};
		}
		if ( val.Kind == UeValueKind.Rotator )
		{
			var r = val.RotVal;
			return fieldName.ToLowerInvariant() switch
			{
				"pitch" => new UeSlot( UeValue.FromInt( r.Pitch ), n => ownerSlot.Write( UeValue.FromRotator( r with { Pitch = n.AsInt() } ) ) ),
				"yaw" => new UeSlot( UeValue.FromInt( r.Yaw ), n => ownerSlot.Write( UeValue.FromRotator( r with { Yaw = n.AsInt() } ) ) ),
				"roll" => new UeSlot( UeValue.FromInt( r.Roll ), n => ownerSlot.Write( UeValue.FromRotator( r with { Roll = n.AsInt() } ) ) ),
				_ => default
			};
		}
		var st = val.AsStruct;
		if ( st == null )
		{
			st = new UeStruct();
			ownerSlot.Write( UeValue.FromStruct( st ) );
		}
		return new UeSlot( st.Get( fieldName ), n =>
		{
			st.Set( fieldName, n );
			ownerSlot.Write( UeValue.FromStruct( st ) );
		} );
	}

	static UeValue PerformPrimitiveCast( byte castType, UeValue v ) => castType switch
	{
		0x39 => UeValue.FromVector( v.AsVector() ),             // RotatorToVector
		0x3A => UeValue.FromInt( v.AsByte() ),                  // ByteToInt
		0x3B => UeValue.FromBool( v.AsByte() != 0 ),            // ByteToBool
		0x3C => UeValue.FromFloat( v.AsByte() ),                // ByteToFloat
		0x3D => UeValue.FromByte( v.AsByte() ),                 // IntToByte
		0x3E => UeValue.FromBool( v.AsInt() != 0 ),             // IntToBool
		0x3F => UeValue.FromFloat( v.AsInt() ),                 // IntToFloat
		0x40 => UeValue.FromByte( (byte)(v.AsBool() ? 1 : 0) ), // BoolToByte
		0x41 => UeValue.FromInt( v.AsBool() ? 1 : 0 ),          // BoolToInt
		0x42 => UeValue.FromFloat( v.AsBool() ? 1f : 0f ),      // BoolToFloat
		0x43 => UeValue.FromByte( v.AsByte() ),                 // FloatToByte
		0x44 => UeValue.FromInt( (int)v.AsFloat() ),            // FloatToInt
		0x45 => UeValue.FromBool( v.AsFloat() != 0f ),          // FloatToBool
		0x46 => UeValue.FromName( v.AsString() ),               // StringToName
		0x47 => UeValue.FromBool( !v.IsNone ),                  // ObjectToBool
		0x48 => UeValue.FromBool( v.AsBool() ),                 // NameToBool
		0x49 => UeValue.FromByte( v.AsByte() ),                 // StringToByte
		0x4A => UeValue.FromInt( v.AsInt() ),                   // StringToInt
		0x4B => UeValue.FromBool( v.AsString().Equals( "True", StringComparison.OrdinalIgnoreCase ) || v.AsInt() != 0 ), // StringToBool
		0x4C => UeValue.FromFloat( v.AsFloat() ),               // StringToFloat
		0x4D => ParseVector( v.AsString() ),                    // StringToVector
		0x4E => ParseRotator( v.AsString() ),                   // StringToRotator
		0x4F => UeValue.FromBool( v.AsVector() != NumVec3.Zero ), // VectorToBool
		0x50 => UeValue.FromRotator( v.AsRotator() ),           // VectorToRotator
		0x51 => UeValue.FromBool( v.AsRotator() != UeRotator.Zero ), // RotatorToBool
		0x52 or 0x53 or 0x54 or 0x55 or 0x56 or 0x57 or 0x58 or 0x59 or 0x5A => UeValue.FromString( v.AsString() ),
		_ => v
	};

	static UeValue ParseVector( string s )
	{
		if ( string.IsNullOrWhiteSpace( s ) ) return UeValue.FromVector( NumVec3.Zero );
		var parts = s.Split( ',' );
		float x = parts.Length > 0 && float.TryParse( parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vx ) ? vx : 0f;
		float y = parts.Length > 1 && float.TryParse( parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vy ) ? vy : 0f;
		float z = parts.Length > 2 && float.TryParse( parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vz ) ? vz : 0f;
		return UeValue.FromVector( new NumVec3( x, y, z ) );
	}

	static UeValue ParseRotator( string s )
	{
		if ( string.IsNullOrWhiteSpace( s ) ) return UeValue.FromRotator( UeRotator.Zero );
		var parts = s.Split( ',' );
		int p = parts.Length > 0 && int.TryParse( parts[0], out var vp ) ? vp : 0;
		int y = parts.Length > 1 && int.TryParse( parts[1], out var vy ) ? vy : 0;
		int r = parts.Length > 2 && int.TryParse( parts[2], out var vr ) ? vr : 0;
		return UeValue.FromRotator( new UeRotator( p, y, r ) );
	}

	UeSlot CallMethod( UeFrame caller, string name, UnrealObjectRef? directRef, bool isGlobal, UeExpr[] argExprs )
	{
		// Evaluate arguments in caller's context before switching receiver!
		var savedRecv = caller.Receiver;
		var savedClass = caller.ClassContext;
		caller.Receiver = caller.Self;
		caller.ClassContext = null;
		var evaluated = new UeSlot[argExprs.Length];
		try
		{
			for ( int i = 0; i < argExprs.Length; i++ )
				evaluated[i] = argExprs[i]( caller );
		}
		finally
		{
			caller.Receiver = savedRecv;
			caller.ClassContext = savedClass;
		}

		var targetObj = savedRecv ?? caller.Self;
		var result = caller.Vm.Call( targetObj, name, evaluated, directRef, _pkg, isGlobal, savedClass );
		return new UeSlot( result );
	}

	/// <summary>Executes a compiled function or state body inside the VM.</summary>
	public static UeValue Execute( UeCompiledBody body, UeFrame frame, int startPc = 0, bool isStateExecution = false )
	{
		if ( body == null || body.Instructions.Length == 0 ) return UeValue.Null;
		var code = body.Instructions;
		int pc = startPc;
		int generation = isStateExecution ? frame.Self.StateGeneration : 0;
		UeValue returnValue = UeValue.Null;

		while ( pc >= 0 && pc < code.Length )
		{
			var ins = code[pc++];
			if ( --frame.Vm.Budget < 0 )
				throw new UeScriptException( $"instruction budget exceeded in {body.DebugName}" );

			switch ( ins.Op )
			{
				case 0x47: // EndOfScript
				case 0x08: // Stop
				case 0x0C: // LabelTable
					if ( isStateExecution ) frame.Self.StatePc = -1;
					return returnValue;

				case 0x42: // DebugInfo
					continue;

				case 0x04: // Return
					returnValue = ins.Expr != null ? ins.Expr( frame ).Value : UeValue.Null;
					return returnValue;

				case 0x06: // Jump
					pc = ins.Target;
					continue;

				case 0x07: // JumpIfNot
					if ( !ins.Expr( frame ).Value.AsBool() )
						pc = ins.Target;
					continue;

				case 0x05: // Switch
					frame.SwitchStack.Push( ins.Expr( frame ).Value );
					continue;

				case 0x0A: // Case
				{
					var switchVal = frame.SwitchStack.Count > 0 ? frame.SwitchStack.Peek() : UeValue.Null;
					if ( ins.Target == 0xFFFF )
					{
						// default: pop switch value and fall through
						if ( frame.SwitchStack.Count > 0 ) frame.SwitchStack.Pop();
						continue;
					}
					var caseVal = ins.Expr( frame ).Value;
					if ( switchVal.EqualsUe( caseVal ) )
					{
						if ( frame.SwitchStack.Count > 0 ) frame.SwitchStack.Pop();
						continue;
					}
					pc = ins.Target;
					continue;
				}

				case 0x0D: // GotoLabel
				{
					string label = ins.Expr( frame ).Value.AsName();
					if ( body.Labels.TryGetValue( label, out int labelPc ) )
					{
						pc = labelPc;
						continue;
					}
					if ( isStateExecution ) frame.Self.StatePc = -1;
					return UeValue.Null;
				}

				case 0x09: // Assert
					ins.Expr?.Invoke( frame );
					continue;

				case 0x2F: // Iterator
				{
					frame.PendingIterator = null;
					ins.Expr( frame );
					var iter = frame.PendingIterator;
					frame.PendingIterator = null;
					if ( iter == null || iter.Items.Count == 0 )
					{
						pc = ins.Target;
						continue;
					}
					var state = new UeIteratorState
					{
						Items = iter.Items,
						TargetSlot = iter.TargetSlot,
						Index = 0,
						BodyPc = pc,
						EndPc = ins.Target
					};
					state.TargetSlot.Write( UeValue.FromObject( state.Items[0] ) );
					frame.Iterators.Push( state );
					continue;
				}

				case 0x31: // IteratorNext
				{
					if ( frame.Iterators.Count == 0 ) continue;
					var state = frame.Iterators.Peek();
					state.Index++;
					if ( state.Index < state.Items.Count )
					{
						state.TargetSlot.Write( UeValue.FromObject( state.Items[state.Index] ) );
						pc = state.BodyPc;
					}
					continue;
				}

				case 0x30: // IteratorPop
					if ( frame.Iterators.Count > 0 ) frame.Iterators.Pop();
					continue;

				default:
					ins.Expr?.Invoke( frame );
					if ( isStateExecution )
					{
						if ( frame.Self.StateGeneration != generation ) return UeValue.Null;
						if ( frame.Self.LatentSleepRemaining > 0f || frame.Self.WaitingForAnim )
						{
							frame.Self.StatePc = pc;
							return UeValue.Null;
						}
					}
					continue;
			}
		}

		if ( isStateExecution ) frame.Self.StatePc = -1;
		return returnValue;
	}
}
