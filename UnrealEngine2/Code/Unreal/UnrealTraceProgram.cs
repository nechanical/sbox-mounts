using System.IO;
using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string, float>, System.Func<string, string, float>, float>;

namespace UnrealEngine2.Unreal;

/// <summary>Executes DoTrace(Vector, Rotator) over query-local actor handles. The game owns collision and damage.</summary>
internal sealed class UnrealTraceProgram
{
	readonly record struct TraceValue( float X, float Y = 0, float Z = 0 )
	{
		public static implicit operator TraceValue( float n ) => new( n );
		public static TraceValue operator +( TraceValue a, TraceValue b ) => new( a.X + b.X, a.Y + b.Y, a.Z + b.Z );
		public static TraceValue operator -( TraceValue a, TraceValue b ) => new( a.X - b.X, a.Y - b.Y, a.Z - b.Z );
		public static TraceValue operator *( TraceValue a, float n ) => new( a.X * n, a.Y * n, a.Z * n );
	}
	sealed class Frame
	{
		public Dictionary<string, float> Data;
		public Func<string, string, float> Host;
		public TraceValue[] Locals;
		public Dictionary<string, float> Writes = new();
		public Dictionary<int, List<TraceValue>> Arrays = new();
		public TraceValue Vector( string key ) => new( Data.GetValueOrDefault( key + "x" ), Data.GetValueOrDefault( key + "y" ), Data.GetValueOrDefault( key + "z" ) );
		public void Vector( string key, TraceValue p )
		{
			Data[key + "x"] = p.X;
			Data[key + "y"] = p.Y;
			Data[key + "z"] = p.Z;
		}
		public List<TraceValue> Array( int slot )
		{
			if ( !Arrays.TryGetValue( slot, out var list ) )
				Arrays[slot] = list = new();
			return list;
		}
	}
	sealed record Expr( Func<Frame, TraceValue> Read, Action<Frame, TraceValue> Write = null, int Array = -1, bool Omitted = false, string NameLiteral = null );
	static readonly Expr None = new( _ => 0, Omitted: true );
	readonly UnrealPackage pkg;
	readonly UnrealReader reader;
	readonly Dictionary<string, int> locals = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<int, string> inputs = new();
	readonly IReadOnlyDictionary<string, float> fields;
	readonly string projectileEvent;
	readonly Dictionary<string, string> projectileInputs = new( StringComparer.OrdinalIgnoreCase );
	int pos, size, depth, tokens;

	UnrealTraceProgram( UnrealPackage pkg, UnrealExport fn, IReadOnlyDictionary<string, float> fields, bool projectile = false )
	{
		this.pkg = pkg;
		this.fields = fields;
		reader = pkg.CreateExportReader( fn );
		pkg.ReadObjectHeader( reader, fn );
		if ( pkg.Version != 128 || pkg.LicenseeVersion != 29 )
			throw Bad( "package version" );
		for ( int i = 0; i < 3; i++ ) reader.ReadCompactIndex();
		int child = reader.ReadCompactIndex();
		reader.ReadCompactIndex();
		if ( projectile ) {
			projectileEvent = fn.ObjectName.ToLowerInvariant();
			string[] args = projectileEvent switch {
				"processtouch" => ["$other", "$hit"], "hitwall" => ["$normal", "$other"],
				"explode" => ["$hit", "$normal"], _ => throw Bad( "unknown projectile event" )
			};
			var visited = new HashSet<int>();
			while ( child > 0 && visited.Add( child ) ) {
				var prop = pkg.ResolveRef( child ).LocalExport;
				if ( prop == null || prop.PackageIndex != fn.Index + 1 || !prop.ClassName.EndsWith( "Property" ) ) break;
				var h = pkg.CreateExportReader( prop );
				pkg.ReadObjectHeader( h, prop );
				h.ReadCompactIndex(); child = h.ReadCompactIndex(); h.Skip( 4 );
				if ( (h.ReadUInt32() & 0x480) == 0x80 && projectileInputs.Count < args.Length )
					projectileInputs[prop.FullName] = args[projectileInputs.Count];
			}
			if ( projectileInputs.Count != args.Length ) throw Bad( "projectile event signature" );
		}
		reader.Skip( 12 );
		size = reader.ReadInt32();
		if ( size is <= 0 or > 32768 )
			throw Bad( "script size" );
	}
	internal static ScriptFunction Decode( UnrealPackage pkg, UnrealExport fn, IReadOnlyDictionary<string, float> fields ) => new UnrealTraceProgram( pkg, fn, fields ).Build();
	internal static ScriptFunction DecodeProjectile( UnrealPackage pkg, UnrealExport fn, IReadOnlyDictionary<string, float> fields )
		=> new UnrealTraceProgram( pkg, fn, fields, projectile: true ).Build();
	InvalidDataException Bad( string message ) => new( $"{projectileEvent ?? "DoTrace"} +{pos}: {message}" );
	byte Byte()
	{
		pos++;
		return reader.ReadByte();
	}
	int Word()
	{
		pos += 2;
		return reader.ReadUInt16();
	}
	int Ref()
	{
		pos += 4;
		return reader.ReadCompactIndex();
	}
	int Int()
	{
		pos += 4;
		return reader.ReadInt32();
	}
	float Float()
	{
		pos += 4;
		return reader.ReadFloat();
	}
	string Name() => pkg.GetName( Ref() ).ToLowerInvariant();
	UnrealObjectRef Obj() => pkg.ResolveRef( Ref() );
	static Expr Const( TraceValue v ) => new( f => v );

	ScriptFunction Build()
	{
		var code = new List<(byte Op, int Jump, Expr Body)>();
		var starts = new Dictionary<int, int>();
		while ( pos < size )
		{
			starts.Add( pos, code.Count );
			byte op = Byte();
			int jump = op is 6 or 7 ? Word() : -1;
			var expr = op switch
			{
				6 or 0x47 => None,
				4 or 7 => Parse(),
				_ => ParseOp( op, null )
			};
			code.Add( (op, jump, expr) );
			if ( code.Count > 1024 )
				throw Bad( "instruction limit" );
		}
		if ( pos != size || code[^1].Op != 0x47 )
			throw Bad( "script boundary" );
		for ( int i = 0; i < code.Count; i++ )
		{
			var ins = code[i];
			if ( ins.Jump < 0 )
				continue;
			if ( !starts.TryGetValue( ins.Jump, out int pc ) )
				throw Bad( "invalid jump" );
			code[i] = (ins.Op, pc, ins.Body);
		}
		var program = code.ToArray();
		return ( data, host ) =>
		{
			var f = new Frame { Data = data, Host = host, Locals = new TraceValue[locals.Count] };
			foreach ( var (slot, key) in inputs )
				f.Locals[slot] = f.Vector( key );
			int pc = 0;
			for ( int steps = 0; steps < 2048 && pc < program.Length; steps++ )
			{
				var ins = program[pc++];
				if ( ins.Op is 4 or 0x47 )
				{
					foreach ( var (key, written) in f.Writes )
						f.Data[key] = written;
					return 1;
				}
				var value = ins.Body.Read( f );
				if ( ins.Op == 6 || ins.Op == 7 && value.X == 0 )
					pc = ins.Jump;
				if ( data.GetValueOrDefault( "$tracefault" ) != 0 )
					break;
			}
			return 0;
		};
	}
	Expr Parse( Expr owner = null )
	{
		if ( ++depth > 48 || ++tokens > 4096 )
			throw Bad( "expression limit" );
		var e = ParseOp( Byte(), owner );
		depth--;
		return e;
	}
	Expr ParseOp( int op, Expr owner )
	{
		switch ( op )
		{
			case 0:
				{
					var p = Obj();
					var prop = p.LocalExport;
					if ( prop == null )
						throw Bad( "local reference" );
					if ( !locals.TryGetValue( p.ObjectPath, out int slot ) )
					{
						if ( locals.Count >= 64 )
							throw Bad( "local limit" );
						locals[p.ObjectPath] = slot = locals.Count;
						var h = pkg.CreateExportReader( prop );
						pkg.ReadObjectHeader( h, prop );
						h.ReadCompactIndex();
						h.ReadCompactIndex();
						h.Skip( 4 );
						uint flags = h.ReadUInt32();
						if ( (flags & 0x80) != 0 )
						{
							if ( projectileEvent != null && projectileInputs.TryGetValue( prop.FullName, out string input ) )
								inputs[slot] = input;
							else
							{
								if ( prop.ClassName != "StructProperty" )
									throw Bad( "trace parameter type" );
								// UStructProperty ends with the referenced struct, after the category name.
								h.ReadCompactIndex();
								var type = pkg.ResolveRef( h.ReadCompactIndex() ).ObjectName;
								inputs[slot] = type switch
								{
									"Vector" => "$start",
									"Rotator" => "$dir",
									_ => throw Bad( "trace parameter " + type )
								};
							}
						}
					}
					return new( f => f.Locals[slot], ( f, v ) => f.Locals[slot] = prop.ClassName == "ByteProperty" ? (TraceValue)(byte)(int)v.X : v,
						prop.ClassName == "ArrayProperty" ? slot : -1 );
				}
			case 1:
			case 2:
				return Field( Obj().ObjectName.ToLowerInvariant(), owner, op == 2 );
			case 0x0b:
				return None;
			case 0x0f:
			case 0x14:
				{
					var dest = Parse();
					var value = Parse();
					RequireWrite( dest );
					return new( f => { var v = value.Read( f ); dest.Write( f, v ); return v; } );
				}
			case 0x10:
				{
					var index = Parse();
					int slot = Parse().Array;
					if ( slot < 0 )
						throw Bad( "array expected" );
					return new( f => { var a = f.Array( slot ); int n = (int)index.Read( f ).X; return n >= 0 && n < a.Count ? a[n] : default; },
						( f, v ) =>
						{
							int n = (int)index.Read( f ).X;
							var a = f.Array( slot );
							if ( n < 0 || n >= 128 )
							{
								f.Data["$tracefault"] = 1;
								return;
							}
							while ( a.Count <= n )
								a.Add( default );
							a[n] = v;
						} );
				}
			case 0x17:
				return Const( 2 );
			case 0x18:
				Word();
				return Parse();
			case 0x19:
				{
					var receiver = Parse();
					Word();
					Byte();
					// Evaluate the receiver once. A nested call's arguments retain the fire mode as Self.
					if ( locals.Count >= 128 )
						throw Bad( "context limit" );
					int slot = locals.Count;
					locals.Add( "$context" + slot, slot );
					var member = Parse( new Expr( f => f.Locals[slot] ) );
					return new( f => { var obj = receiver.Read( f ); f.Locals[slot] = obj; return obj.X == 0 ? default : member.Read( f ); } );
				}
			case 0x1b:
				return Call( Name(), Args(), owner );
			case 0x1c:
				var method = Obj();
				var args = Args();
				if ( projectileEvent != null && method.PackageName == "Engine" && method.ObjectPath.Equals( "Projectile.Explode", StringComparison.OrdinalIgnoreCase ) )
					return new( f => f.Host( "destroy", "" ) );
				return Call( method.ObjectName.ToLowerInvariant(), args, owner );
			case 0x1d:
				return Const( Int() );
			case 0x1e:
				return Const( Float() );
			case 0x21 when projectileEvent != null:
				return new( f => 0, NameLiteral: Name() );
			case 0x22:
				{
					int pitch = Int(), yaw = Int();
					Int();
					return Const( Forward( pitch, yaw ) );
				}
			case 0x23:
				return Const( new TraceValue( Float(), Float(), Float() ) );
			case 0x24:
			case 0x2c:
				return Const( Byte() );
			case 0x25:
			case 0x28:
			case 0x2a:
				return Const( 0 );
			case 0x26:
			case 0x27:
				return Const( 1 );
			case 0x2d:
				return Parse( owner );
			case 0x2e:
				{
					string type = Obj().ObjectName.ToLowerInvariant();
					var val = Parse();
					if ( type is not ("pawn" or "kfmonster" or "kfpawn" or "kfhumanpawn" or "extendedzcollision" or "hitscanblockingvolume" or "kfweaponattachment") )
						throw Bad( "cast " + type );
					return new( f => { var actor = val.Read( f ); f.Data["$actor"] = actor.X; return f.Host( "isa", type ) != 0 ? actor : default; } );
				}
			case 0x36:
				{
					var axis = Obj().ObjectName.ToLowerInvariant();
					var v = Parse();
					return axis switch
					{
						"x" => new( f => v.Read( f ).X ),
						"y" => new( f => v.Read( f ).Y ),
						"z" => new( f => v.Read( f ).Z ),
						_ => throw Bad( "struct member " + axis )
					};
				}
			case 0x37:
				{
					int slot = Parse().Array;
					if ( slot < 0 )
						throw Bad( "array length" );
					return new( f => f.Array( slot ).Count );
				}
			case 0x39:
				{
					int cast = Byte();
					var v = Parse();
					return cast switch
					{
						0x39 or 0x3a or 0x3c or 0x3f => v,
						0x44 => new( f => (int)v.Read( f ).X ),
						0x43 or 0x3d => new( f => (byte)(int)v.Read( f ).X ),
						_ => throw Bad( $"cast 0x{cast:X}" )
					};
				}
			default:
				if ( op < 0x60 )
					throw Bad( $"opcode 0x{op:X}" );
				int native = op < 0x70 ? (op - 0x60) * 256 + Byte() : op;
				return Native( native, Args(), owner );
		}
	}
	static TraceValue Forward( int pitch, int yaw )
	{
		float p = pitch * (MathF.PI / 32768f), y = yaw * (MathF.PI / 32768f);
		return new( MathF.Cos( p ) * MathF.Cos( y ), MathF.Cos( p ) * MathF.Sin( y ), MathF.Sin( p ) );
	}
	Expr Field( string key, Expr owner, bool defaults )
	{
		if ( owner == null )
		{
			if ( projectileEvent != null ) {
				if ( key == "location" ) return new( f => f.Vector( "$origin" ) );
				if ( key == "velocity" ) return new( f => f.Vector( "$velocity" ) );
				if ( key == "mydamagetype" ) return Const( 0 );
			}
			if ( key == "instigator" )
				return Const( 1 );
			if ( key == "weapon" )
				return Const( 2 );
			if ( key == "level" )
				return Const( 3 );
			if ( fields.TryGetValue( key, out var initial ) )
				return defaults ? Const( initial ) : new( f => f.Writes.GetValueOrDefault( key, f.Data.GetValueOrDefault( key, initial ) ),
					( f, value ) => f.Writes[key] = value.X );
			if ( key is "tracerange" or "damagemin" or "damagemax" or "momentum" or "damagetype" )
				return new( f => defaults ? fields.GetValueOrDefault( key, f.Data.GetValueOrDefault( "$" + key ) ) :
					f.Data.GetValueOrDefault( key, fields.GetValueOrDefault( key, f.Data.GetValueOrDefault( "$" + key ) ) ) );
		}
		else
		{
			if ( key == "effectoffset" )
				return new( f => f.Vector( "$offset" ) );
			if ( key == "location" )
				return new( f =>
			{
				f.Data["$actor"] = owner.Read( f ).X;
				f.Host( "location", "" );
				return f.Vector( "$location" );
			} );
			if ( key == "hand" )
				return Const( 1 );
			if ( key is "auxcollisioncylinder" or "base" or "owner" or "thirdpersonactor" )
				return Const( 0 );
			if ( key is "bworldgeometry" or "bdeleteme" || projectileEvent != null && key is ("bprojtarget" or "bblockactors") )
				return new( f => { f.Data["$actor"] = owner.Read( f ).X; return f.Host( "property", key ); } );
		}
		throw Bad( "field " + key );
	}
	List<Expr> Args()
	{
		var a = new List<Expr>();
		while ( true )
		{
			reader.EnsureRemaining( 1 );
			if ( reader.Buffer[reader.Position] == 0x16 )
			{
				Byte();
				return a;
			}
			if ( a.Count >= 12 )
				throw Bad( "argument limit" );
			a.Add( Parse() );
		}
	}
	void RequireWrite( Expr e )
	{
		if ( e.Write == null )
			throw Bad( "out parameter requires a variable" );
	}

	Expr Call( string name, List<Expr> a, Expr owner )
	{
		if ( projectileEvent != null ) {
			if ( name == "hurtradius" && owner == null && a.Count == 5 )
				return new( f => {
					f.Data["$amount"] = a[0].Read( f ).X; f.Data["$radius"] = a[1].Read( f ).X;
					f.Vector( "$impact", a[4].Read( f ) ); return f.Host( "radial", "" );
				} );
			if ( name == "explode" && owner == null && a.Count == 2 && projectileEvent != "explode" )
				return new( f => { f.Vector( "$impact", a[0].Read( f ) ); f.Vector( "$impactnormal", a[1].Read( f ) ); return f.Host( "explode", "" ); } );
			if ( name == "hitwall" && projectileEvent == "processtouch" && owner == null && a.Count == 2 )
				return new( f => { f.Vector( "$impactnormal", a[0].Read( f ) ); f.Data["$wall"] = a[1].Read( f ).X; return f.Host( "hitwall", "" ); } );
			if ( name != "takedamage" ) throw Bad( "projectile call " + name );
		}
		switch ( name )
		{
			case "maxrange" when a.Count == 0:
				return new( f =>
			{
				float max = f.Data["$tracerange"];
				float fog = f.Data.GetValueOrDefault( "$fogrange", max );
				return f.Data["tracerange"] = Math.Min( max, Math.Max( 8000f, fog ) );
			} );
			case "weaponcentered" when a.Count == 0:
				return new( f => f.Data.GetValueOrDefault( "$centered" ) );
			case "calcdrawoffset" when a.Count == 1:
				return new( f => f.Vector( "$draw" ) );
			case "getviewaxes" when a.Count == 3:
				foreach ( var e in a )
					RequireWrite( e );
				return new( f => { a[0].Write( f, f.Vector( "$forward" ) ); a[1].Write( f, f.Vector( "$right" ) ); a[2].Write( f, f.Vector( "$up" ) ); return 0; } );
			case "takedamage" when a.Count is >= 5 and <= 6:
			case "processlocationaldamage" when a.Count == 6:
				if ( owner == null )
					throw Bad( "damage receiver" );
				return new( f =>
				{
					float receiver = owner.Read( f ).X;
					f.Data["$damage"] = a[0].Read( f ).X;
					f.Vector( "$impact", a[2].Read( f ) );
					f.Vector( "$impulse", a[3].Read( f ) );
					f.Data["$actor"] = receiver;
					return f.Host( "damage", "" );
				} );
			case "updatehit" when a.Count == 3:
				return None; // Game presents the impact from the scene query.
			default:
				throw Bad( "call " + name );
		}
	}
	Expr Native( int op, List<Expr> a, Expr owner )
	{
		if ( projectileEvent != null ) {
			if ( op == 303 && owner != null && a.Count == 1 && a[0].NameLiteral is { } className )
				return new( f => { f.Data["$actor"] = owner.Read( f ).X; return f.Host( "isa", className ); } );
			if ( op == 279 && owner == null && a.Count == 0 ) return new( f => f.Host( "destroy", "" ) );
			if ( op is 548 or 277 or 999 or 262 ) throw Bad( "projectile native " + op );
		}
		if ( op == 548 && a.Count is 1 or 2 ) // Actor.FastTrace
		{
			return new( f =>
			{
				f.Vector( "$from", a.Count == 2 && !a[1].Omitted ? a[1].Read( f ) : f.Vector( "$origin" ) );
				f.Vector( "$to", a[0].Read( f ) );
				f.Vector( "$extent", default );
				f.Data["$actors"] = 0;
				return f.Host( "trace", "" ) == 0 ? 1 : 0;
			} );
		}
		if ( op is 277 or 999 )
		{
			bool points = op == 999;
			int start = points ? 4 : 3;
			if ( a.Count < 3 || a.Count > (points ? 7 : 6) )
				throw Bad( "trace arguments" );
			RequireWrite( a[0] );
			RequireWrite( a[1] );
			if ( points && (a.Count < 4 || a[3].Array < 0) )
				throw Bad( "hit points array" );
			return new( f =>
			{
				f.Vector( "$from", a.Count > start && !a[start].Omitted ? a[start].Read( f ) : f.Vector( "$origin" ) );
				f.Vector( "$to", a[2].Read( f ) );
				const int extent = 5;
				f.Vector( "$extent", a.Count > extent ? a[extent].Read( f ) : default );
				f.Data["$actors"] = points || a.Count < 5 || a[4].Omitted || a[4].Read( f ).X != 0 ? 1 : 0;
				float id = f.Host( "trace", "" );
				a[0].Write( f, f.Vector( "$hit" ) );
				a[1].Write( f, f.Vector( "$normal" ) );
				if ( points )
				{
					var hits = f.Array( a[3].Array );
					hits.Clear();
					if ( id != 0 )
						hits.Add( f.Data.GetValueOrDefault( "$hitpoint" ) );
				}
				return id;
			} );
		}
		if ( op == 262 && owner != null && a.Count is >= 1 and <= 3 )
			return new( f => { f.Data["$actor"] = owner.Read( f ).X; return f.Host( a[0].Read( f ).X == 0 ? "ignore" : "restore", "" ); } );
		if ( a.Count == 1 )
		{
			if ( op is 139 or 140 or 165 or 166 or 137 or 138 or 163 or 164 )
			{
				RequireWrite( a[0] );
				return new( f => { var old = a[0].Read( f ); var next = old.X + (op % 2 == 1 ? 1 : -1); a[0].Write( f, next ); return op is 139 or 140 or 165 or 166 ? old : (TraceValue)next; } );
			}
			if ( op == 129 )
				return new( f => a[0].Read( f ).X == 0 ? 1 : 0 );
			if ( op is 225 or 226 )
				return new( f =>
			{
				var v = a[0].Read( f );
				float length = MathF.Sqrt( v.X * v.X + v.Y * v.Y + v.Z * v.Z );
				return op == 225 ? (TraceValue)length : length > 0 ? v * (1 / length) : default;
			} );
			if ( op == 211 )
				return new( f => a[0].Read( f ) * -1 );
		}
		if ( a.Count != 2 )
			throw Bad( "native " + op );
		var left = a[0].Read;
		var right = a[1].Read;
		return op switch
		{
			130 => new( f => left( f ).X != 0 && right( f ).X != 0 ? 1 : 0 ),
			132 => new( f => left( f ).X != 0 || right( f ).X != 0 ? 1 : 0 ),
			114 or 154 or 180 => new( f => left( f ).X == right( f ).X ? 1 : 0 ),
			119 or 155 or 181 => new( f => left( f ).X != right( f ).X ? 1 : 0 ),
			150 or 176 => new( f => left( f ).X < right( f ).X ? 1 : 0 ),
			151 or 177 => new( f => left( f ).X > right( f ).X ? 1 : 0 ),
			152 or 178 => new( f => left( f ).X <= right( f ).X ? 1 : 0 ),
			153 or 179 => new( f => left( f ).X >= right( f ).X ? 1 : 0 ),
			144 or 171 or 212 => new( f => left( f ) * right( f ).X ),
			213 => new( f => right( f ) * left( f ).X ),
			146 or 174 or 215 => new( f => left( f ) + right( f ) ),
			147 or 175 or 216 => new( f => left( f ) - right( f ) ),
			145 => new( f => { int x = (int)left( f ).X, y = (int)right( f ).X; return y == 0 ? 0 : (float)((long)x / y); } ),
			172 or 214 => new( f => { var x = left( f ); float y = right( f ).X; return y == 0 ? default : x * (1 / y); } ),
			182 or 183 => ScaleAssign( a[0], a[1], divide: op == 183 ),
			_ => throw Bad( "native " + op )
		};
	}
	Expr ScaleAssign( Expr left, Expr right, bool divide )
	{
		RequireWrite( left );
		return new( f =>
		{
			var value = left.Read( f );
			float factor = right.Read( f ).X;
			if ( divide ) factor = factor == 0 ? 0 : 1 / factor;
			var result = value * factor;
			left.Write( f, result );
			return result;
		} );
	}
}
