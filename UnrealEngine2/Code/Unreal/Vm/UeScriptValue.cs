using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NumVec3 = System.Numerics.Vector3;

namespace UnrealEngine2.Unreal.Vm;

/// <summary>Value kind stored inside a <see cref="UeValue"/>.</summary>
public enum UeValueKind : byte
{
	None,
	Int,
	Float,
	Bool,
	Byte,
	Name,
	String,
	Vector,
	Rotator,
	Object,
	Class,
	Struct,
	Array
}

/// <summary>UE2 integer rotator (65536 units = 360 degrees).</summary>
public readonly record struct UeRotator( int Pitch, int Yaw, int Roll )
{
	public static readonly UeRotator Zero = new( 0, 0, 0 );

	public UeRotator Normalized() => new( NormalizeAxis( Pitch ), NormalizeAxis( Yaw ), NormalizeAxis( Roll ) );

	public static int NormalizeAxis( int angle )
	{
		angle &= 0xFFFF;
		return angle > 0x7FFF ? angle - 0x10000 : angle;
	}

	public NumVec3 ToForwardVector()
	{
		const float ToRad = MathF.PI * 2f / 65536f;
		float p = Pitch * ToRad;
		float y = Yaw * ToRad;
		float cp = MathF.Cos( p );
		return new NumVec3( cp * MathF.Cos( y ), cp * MathF.Sin( y ), MathF.Sin( p ) );
	}

	public static UeRotator FromVector( NumVec3 v )
	{
		const float ToUnits = 65536f / (MathF.PI * 2f);
		int yaw = (int)MathF.Round( MathF.Atan2( v.Y, v.X ) * ToUnits ) & 0xFFFF;
		int pitch = (int)MathF.Round( MathF.Atan2( v.Z, MathF.Sqrt( v.X * v.X + v.Y * v.Y ) ) * ToUnits ) & 0xFFFF;
		return new UeRotator( pitch, yaw, 0 );
	}

	public void GetAxes( out NumVec3 x, out NumVec3 y, out NumVec3 z )
	{
		const float ToRad = MathF.PI * 2f / 65536f;
		float sp = MathF.Sin( Pitch * ToRad ), cp = MathF.Cos( Pitch * ToRad );
		float sy = MathF.Sin( Yaw * ToRad ), cy = MathF.Cos( Yaw * ToRad );
		float sr = MathF.Sin( Roll * ToRad ), cr = MathF.Cos( Roll * ToRad );
		x = new NumVec3( cp * cy, cp * sy, sp );
		y = new NumVec3( sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp );
		z = new NumVec3( -(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp );
	}

	public override string ToString() => $"{Pitch},{Yaw},{Roll}";
}

/// <summary>Tagged runtime value for the KF1 (UE2 v128) UnrealScript VM.</summary>
public readonly struct UeValue
{
	public UeValueKind Kind { get; }
	public int IntVal { get; }
	public float FloatVal { get; }
	public NumVec3 VecVal { get; }
	public UeRotator RotVal { get; }
	public object RefVal { get; }

	public static readonly UeValue Null = default;
	public static readonly UeValue Zero = FromInt( 0 );
	public static readonly UeValue One = FromInt( 1 );
	public static readonly UeValue True = FromBool( true );
	public static readonly UeValue False = FromBool( false );

	UeValue( UeValueKind kind, int i = 0, float f = 0f, NumVec3 v = default, UeRotator r = default, object obj = null )
	{
		Kind = kind;
		IntVal = i;
		FloatVal = f;
		VecVal = v;
		RotVal = r;
		RefVal = obj;
	}

	public static UeValue FromInt( int v ) => new( UeValueKind.Int, i: v );
	public static UeValue FromByte( byte v ) => new( UeValueKind.Byte, i: v );
	public static UeValue FromBool( bool v ) => new( UeValueKind.Bool, i: v ? 1 : 0 );
	public static UeValue FromFloat( float v ) => new( UeValueKind.Float, f: float.IsFinite( v ) ? v : 0f );
	public static UeValue FromName( string v ) => new( UeValueKind.Name, obj: string.IsNullOrEmpty( v ) ? "None" : v );
	public static UeValue FromString( string v ) => new( UeValueKind.String, obj: v ?? "" );
	public static UeValue FromVector( NumVec3 v ) => new( UeValueKind.Vector, v: v );
	public static UeValue FromRotator( UeRotator r ) => new( UeValueKind.Rotator, r: r );
	public static UeValue FromObject( UeObject o ) => o == null ? Null : new( UeValueKind.Object, obj: o );
	public static UeValue FromClass( UeClass c ) => c == null ? Null : new( UeValueKind.Class, obj: c );
	public static UeValue FromStruct( UeStruct s ) => s == null ? Null : new( UeValueKind.Struct, obj: s );
	public static UeValue FromArray( UeArray a ) => a == null ? Null : new( UeValueKind.Array, obj: a );

	public bool IsNone => Kind == UeValueKind.None || (Kind == UeValueKind.Object && RefVal == null) || (Kind == UeValueKind.Class && RefVal == null);
	public UeObject AsObject => Kind == UeValueKind.Object ? (UeObject)RefVal : null;
	public UeClass AsClass => Kind == UeValueKind.Class ? (UeClass)RefVal : null;
	public UeStruct AsStruct => Kind == UeValueKind.Struct ? (UeStruct)RefVal : null;
	public UeArray AsArray => Kind == UeValueKind.Array ? (UeArray)RefVal : null;

	public int AsInt() => Kind switch
	{
		UeValueKind.Int or UeValueKind.Byte or UeValueKind.Bool => IntVal,
		UeValueKind.Float => (int)FloatVal,
		UeValueKind.String when int.TryParse( (string)RefVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n ) => n,
		UeValueKind.String when float.TryParse( (string)RefVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float f ) => (int)f,
		_ => 0
	};

	public byte AsByte() => (byte)(AsInt() & 0xFF);

	public float AsFloat() => Kind switch
	{
		UeValueKind.Float => FloatVal,
		UeValueKind.Int or UeValueKind.Byte or UeValueKind.Bool => IntVal,
		UeValueKind.String when float.TryParse( (string)RefVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float f ) && float.IsFinite( f ) => f,
		_ => 0f
	};

	public bool AsBool() => Kind switch
	{
		UeValueKind.None => false,
		UeValueKind.Bool or UeValueKind.Int or UeValueKind.Byte => IntVal != 0,
		UeValueKind.Float => FloatVal != 0f,
		UeValueKind.Name => RefVal is string n && !string.IsNullOrEmpty( n ) && !n.Equals( "None", StringComparison.OrdinalIgnoreCase ),
		UeValueKind.String => !string.IsNullOrEmpty( (string)RefVal ),
		UeValueKind.Vector => VecVal != NumVec3.Zero,
		UeValueKind.Rotator => RotVal != UeRotator.Zero,
		UeValueKind.Object => RefVal is UeObject o && !o.Destroyed,
		UeValueKind.Class => RefVal != null,
		UeValueKind.Struct => RefVal != null,
		UeValueKind.Array => RefVal is UeArray a && a.Count > 0,
		_ => false
	};

	public string AsName() => Kind switch
	{
		UeValueKind.Name or UeValueKind.String => RefVal as string ?? "None",
		UeValueKind.Object => AsObject?.Name ?? "None",
		UeValueKind.Class => AsClass?.ObjectName ?? "None",
		_ => "None"
	};

	public string AsString() => Kind switch
	{
		UeValueKind.None => "",
		UeValueKind.Int or UeValueKind.Byte => IntVal.ToString( CultureInfo.InvariantCulture ),
		UeValueKind.Bool => IntVal != 0 ? "True" : "False",
		UeValueKind.Float => FloatVal.ToString( "0.00", CultureInfo.InvariantCulture ),
		UeValueKind.Name => RefVal as string ?? "None",
		UeValueKind.String => RefVal as string ?? "",
		UeValueKind.Vector => $"{VecVal.X:0.00},{VecVal.Y:0.00},{VecVal.Z:0.00}",
		UeValueKind.Rotator => RotVal.ToString(),
		UeValueKind.Object => AsObject?.QualifiedName ?? "None",
		UeValueKind.Class => AsClass?.QualifiedName ?? "None",
		_ => ""
	};

	public NumVec3 AsVector() => Kind switch
	{
		UeValueKind.Vector => VecVal,
		UeValueKind.Rotator => RotVal.ToForwardVector(),
		UeValueKind.Struct when AsStruct is { } s => new NumVec3( s.Get( "X" ).AsFloat(), s.Get( "Y" ).AsFloat(), s.Get( "Z" ).AsFloat() ),
		_ => NumVec3.Zero
	};

	public UeRotator AsRotator() => Kind switch
	{
		UeValueKind.Rotator => RotVal,
		UeValueKind.Vector => UeRotator.FromVector( VecVal ),
		UeValueKind.Struct when AsStruct is { } s => new UeRotator( s.Get( "Pitch" ).AsInt(), s.Get( "Yaw" ).AsInt(), s.Get( "Roll" ).AsInt() ),
		_ => UeRotator.Zero
	};

	public bool EqualsUe( UeValue other )
	{
		if ( IsNone && other.IsNone ) return true;
		if ( Kind == UeValueKind.Class || other.Kind == UeValueKind.Class )
			return string.Equals( AsClass?.QualifiedName, other.AsClass?.QualifiedName, StringComparison.OrdinalIgnoreCase );
		if ( Kind == UeValueKind.Object || other.Kind == UeValueKind.Object )
			return ReferenceEquals( AsObject, other.AsObject );
		if ( Kind == UeValueKind.Name || other.Kind == UeValueKind.Name )
			return string.Equals( AsName(), other.AsName(), StringComparison.OrdinalIgnoreCase );
		if ( Kind == UeValueKind.String || other.Kind == UeValueKind.String )
			return string.Equals( AsString(), other.AsString(), StringComparison.Ordinal );
		if ( Kind == UeValueKind.Vector || other.Kind == UeValueKind.Vector )
			return AsVector() == other.AsVector();
		if ( Kind == UeValueKind.Rotator || other.Kind == UeValueKind.Rotator )
			return AsRotator() == other.AsRotator();
		if ( Kind == UeValueKind.Struct && other.Kind == UeValueKind.Struct )
			return AsStruct.EqualsStruct( other.AsStruct );
		if ( Kind == UeValueKind.Float || other.Kind == UeValueKind.Float )
			return AsFloat() == other.AsFloat();
		return AsInt() == other.AsInt();
	}

	public UeValue DeepCopy( ref int budget, int depth = 0 )
	{
		if ( depth > 32 || --budget < 0 ) throw new UeScriptException( "value copy budget exceeded" );
		if ( Kind == UeValueKind.Struct && AsStruct is { } s )
		{
			var copy = new UeStruct( s.StructName );
			foreach ( var (k, v) in s.Fields )
				copy.Fields[k] = v.DeepCopy( ref budget, depth + 1 );
			return FromStruct( copy );
		}
		if ( Kind == UeValueKind.Array && AsArray is { } a )
		{
			var copy = new UeArray( a.ElementFactory );
			foreach ( var item in a.Items )
				copy.Items.Add( item.DeepCopy( ref budget, depth + 1 ) );
			return FromArray( copy );
		}
		return this;
	}

	public override string ToString() => $"{Kind}({AsString()})";
}

/// <summary>Value-typed UE2 struct instance.</summary>
public sealed class UeStruct
{
	public string StructName { get; }
	public Dictionary<string, UeValue> Fields { get; } = new( StringComparer.OrdinalIgnoreCase );

	public UeStruct( string structName = "" ) => StructName = structName ?? "";

	public UeValue Get( string name ) => Fields.TryGetValue( name, out var v ) ? v : UeValue.Null;
	public void Set( string name, UeValue value ) => Fields[name] = value;

	public bool EqualsStruct( UeStruct other )
	{
		if ( other == null || Fields.Count != other.Fields.Count ) return false;
		foreach ( var (k, v) in Fields )
			if ( !other.Fields.TryGetValue( k, out var ov ) || !v.EqualsUe( ov ) ) return false;
		return true;
	}
}

/// <summary>UE2 dynamic or fixed array.</summary>
public sealed class UeArray
{
	public const int MaxLength = 2048;

	public Func<UeValue> ElementFactory { get; }
	public List<UeValue> Items { get; } = new();
	public int Count => Items.Count;

	public UeArray( Func<UeValue> elementFactory = null )
	{
		ElementFactory = elementFactory ?? (() => UeValue.Null);
	}

	public UeValue Get( int index )
	{
		if ( index < 0 || index >= MaxLength ) throw new UeScriptException( $"array index {index} out of bounds" );
		return index < Items.Count ? Items[index] : ElementFactory();
	}

	public void Set( int index, UeValue value )
	{
		if ( index < 0 || index >= MaxLength ) throw new UeScriptException( $"array index {index} out of bounds" );
		if ( index >= Items.Count ) Resize( index + 1 );
		Items[index] = value;
	}

	public void Resize( int count )
	{
		if ( count < 0 || count > MaxLength ) throw new UeScriptException( $"array size {count} exceeds limit" );
		if ( count < Items.Count ) Items.RemoveRange( count, Items.Count - count );
		while ( Items.Count < count ) Items.Add( ElementFactory() );
	}

	public void Insert( int index, int count )
	{
		if ( index < 0 || index > Items.Count || count < 0 || count > MaxLength - Items.Count )
			throw new UeScriptException( $"array insert({index}, {count}) invalid" );
		if ( count == 0 ) return;
		var inserted = new UeValue[count];
		for ( int i = count - 1; i >= 0; i-- ) inserted[i] = ElementFactory();
		Items.InsertRange( index, inserted );
	}

	public void Remove( int index, int count )
	{
		if ( index < 0 || index > Items.Count || count < 0 || count > Items.Count - index )
			throw new UeScriptException( $"array remove({index}, {count}) invalid" );
		if ( count > 0 ) Items.RemoveRange( index, count );
	}
}

/// <summary>Readable/writable lvalue slot for assignments, compound operators, and out parameters.</summary>
public readonly struct UeSlot
{
	public UeValue Value { get; }
	public Action<UeValue> Writer { get; }
	public bool IsWritable => Writer != null;

	public UeSlot( UeValue value, Action<UeValue> writer = null )
	{
		Value = value;
		Writer = writer;
	}

	public UeValue Write( UeValue value )
	{
		Writer?.Invoke( value );
		return value;
	}
}

/// <summary>Live UObject / AActor instance inside the server-side VM.</summary>
public sealed class UeObject
{
	public UeClass Class { get; }
	public string Name { get; set; }
	public UeObject Outer { get; set; }
	public int HostId { get; set; } = -1;
	public bool Destroyed { get; set; }
	internal UeScriptVm Vm { get; init; }

	public Dictionary<string, UeValue> Fields { get; } = new( StringComparer.OrdinalIgnoreCase );

	// State machine execution state
	public string StateName { get; set; } = "";
	public int StatePc { get; set; } = -1;
	public int StateGeneration { get; set; }
	public float LatentSleepRemaining { get; set; }
	public bool WaitingForAnim { get; set; }

	// Actor timer state
	public float TimerRate { get; set; }
	public float TimerRemaining { get; set; }
	public bool TimerLoop { get; set; }

	// Probe enable/disable mask overrides
	public HashSet<string> DisabledProbes { get; } = new( StringComparer.OrdinalIgnoreCase );

	public string QualifiedName => Outer != null ? $"{Outer.Name}.{Name}" : $"{Class?.PackageName ?? "Transient"}.{Name}";

	public UeObject( UeClass cls, string name, UeObject outer = null )
	{
		Class = cls;
		Name = name ?? cls?.ObjectName ?? "None";
		Outer = outer;
	}

	public bool IsA( string className ) => Class != null && Class.IsA( className );

	public UeValue GetField( string name )
	{
		if ( name.Equals( "Name", StringComparison.OrdinalIgnoreCase ) ) return UeValue.FromName( Name );
		if ( name.Equals( "Class", StringComparison.OrdinalIgnoreCase ) ) return UeValue.FromClass( Class );
		if ( name.Equals( "Outer", StringComparison.OrdinalIgnoreCase ) ) return UeValue.FromObject( Outer );
		if ( name.Equals( "bDeleteMe", StringComparison.OrdinalIgnoreCase ) ) return UeValue.FromBool( Destroyed );
		if ( Fields.TryGetValue( name, out var v ) ) return v;
		if ( Class != null && Class.Defaults.TryGetValue( name, out var def ) )
		{
			bool charge = Vm?.IsExecuting == true;
			int initialBudget = charge ? Math.Min( Vm.Budget, 4096 ) : 4096;
			int budget = initialBudget;
			var copy = def.DeepCopy( ref budget );
			if ( charge ) Vm.ChargeWork( initialBudget - budget );
			Fields[name] = copy;
			return copy;
		}
		if ( Class != null && Class.PropertyTemplates.TryGetValue( name, out var factory ) )
		{
			if ( Vm?.IsExecuting == true ) Vm.ChargeWork( 1 );
			var created = factory();
			Fields[name] = created;
			return created;
		}
		return UeValue.Null;
	}

	public void SetField( string name, UeValue value )
	{
		if ( name.Equals( "Name", StringComparison.OrdinalIgnoreCase ) ) { Name = value.AsName(); return; }
		Fields[name] = value;
	}

	public UeSlot GetFieldSlot( string name ) => new( GetField( name ), v => SetField( name, v ) );

	public override string ToString() => $"{Class?.QualifiedName ?? "Object"}'{Name}'";
}

/// <summary>Metadata for a single UClass loaded from a UE2 package.</summary>
public sealed class UeClass
{
	public string PackageName { get; }
	public string ObjectName { get; }
	public string QualifiedName => $"{PackageName}.{ObjectName}";
	public UeClass Super { get; internal set; }
	public uint ClassFlags { get; internal set; }
	public bool IsAbstract => (ClassFlags & 1u) != 0;

	public UnrealPackage SourcePackage { get; internal set; }
	public UnrealExport SourceExport { get; internal set; }

	/// <summary>Merged default property values (child overrides parent).</summary>
	public Dictionary<string, UeValue> Defaults { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Empty default value factories for declared properties (so uninitialized arrays/structs/vectors work).</summary>
	public Dictionary<string, Func<UeValue>> PropertyTemplates { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Inner element metadata for dynamic array properties (className + optional structName).</summary>
	public Dictionary<string, (string ElementClass, string StructName)> ArrayElementTypes { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Declared methods on this class (not inherited; lookup walks Super).</summary>
	public Dictionary<string, UeFunction> Methods { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Declared states on this class (lookup walks Super).</summary>
	public Dictionary<string, UeState> States { get; } = new( StringComparer.OrdinalIgnoreCase );

	public UeClass( string packageName, string objectName )
	{
		PackageName = packageName;
		ObjectName = objectName;
	}

	public bool IsA( string className )
	{
		if ( string.IsNullOrEmpty( className ) ) return false;
		for ( var c = this; c != null; c = c.Super )
		{
			if ( c.ObjectName.Equals( className, StringComparison.OrdinalIgnoreCase )
				|| c.QualifiedName.Equals( className, StringComparison.OrdinalIgnoreCase ) )
				return true;
		}
		return false;
	}

	public bool IsChildOf( UeClass other )
	{
		if ( other == null ) return false;
		for ( var c = this; c != null; c = c.Super )
			if ( c == other || c.QualifiedName.Equals( other.QualifiedName, StringComparison.OrdinalIgnoreCase ) )
				return true;
		return false;
	}

	public UeFunction FindMethod( string name, string stateName = null, bool skipState = false, UeClass startAt = null )
	{
		if ( !skipState && !string.IsNullOrEmpty( stateName ) )
		{
			for ( var c = startAt ?? this; c != null; c = c.Super )
			{
				if ( c.States.TryGetValue( stateName, out var st ) && st.Methods.TryGetValue( name, out var sfn ) )
					return sfn;
			}
		}
		for ( var c = startAt ?? this; c != null; c = c.Super )
		{
			if ( c.Methods.TryGetValue( name, out var fn ) )
				return fn;
		}
		return null;
	}

	public UeState FindState( string stateName )
	{
		if ( string.IsNullOrEmpty( stateName ) ) return null;
		for ( var c = this; c != null; c = c.Super )
			if ( c.States.TryGetValue( stateName, out var st ) )
				return st;
		return null;
	}

	public UeState FindAutoState()
	{
		for ( var c = this; c != null; c = c.Super )
		{
			foreach ( var st in c.States.Values )
				if ( st.IsAuto ) return st;
		}
		return null;
	}

	public override string ToString() => $"Class'{QualifiedName}'";
}

/// <summary>Formal parameter descriptor for a UFunction.</summary>
public readonly record struct UeParameter( string Name, string PropertyClass, bool IsOut, bool IsOptional );

/// <summary>Compiled or native UFunction descriptor.</summary>
public sealed class UeFunction
{
	public UeClass OwnerClass { get; init; }
	public string Name { get; init; }
	public string QualifiedName { get; init; }
	public UnrealPackage Package { get; init; }
	public UnrealExport Export { get; init; }
	public bool IsNative { get; internal set; }
	public ushort NativeIndex { get; internal set; }
	public uint FunctionFlags { get; internal set; }
	public UeParameter[] Parameters { get; internal set; } = [];
	public Dictionary<string, Func<UeValue>> LocalTemplates { get; } = new( StringComparer.OrdinalIgnoreCase );

	internal bool MetadataLoaded { get; set; }
	internal UeCompiledBody Compiled { get; set; }
	internal string CompileError { get; set; }
	public Func<UeScriptVm, UeObject, UeSlot[], UeValue> NativeOverride { get; set; }
}

/// <summary>Compiled UState descriptor.</summary>
public sealed class UeState
{
	public UeClass OwnerClass { get; init; }
	public string Name { get; init; }
	public UnrealPackage Package { get; init; }
	public UnrealExport Export { get; init; }
	public bool IsAuto { get; internal set; }
	public ulong ProbeMask { get; internal set; } = ulong.MaxValue;
	public ulong IgnoreMask { get; internal set; } = ulong.MaxValue;
	public Dictionary<string, UeFunction> Methods { get; } = new( StringComparer.OrdinalIgnoreCase );

	internal bool MetadataLoaded { get; set; }
	internal UeCompiledBody Compiled { get; set; }
	internal string CompileError { get; set; }
}

/// <summary>Runtime/validation error thrown by the sandboxed UnrealScript VM.</summary>
public sealed class UeScriptException : IOException
{
	public UeScriptException( string message ) : base( message ) { }
}
