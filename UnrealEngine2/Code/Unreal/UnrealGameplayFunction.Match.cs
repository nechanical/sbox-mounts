using System.Globalization;

namespace UnrealEngine2.Unreal;

// Configuration scripts run on a small in-memory KFGameType object graph. References to
// array elements and struct members stay writable across calls with out parameters.
internal sealed partial class UnrealGameplayFunction
{
	internal sealed class RuleObject : Dictionary<string,object>
	{
		internal bool LocalFields { get; init; }
		internal bool IsStruct { get; init; }
		internal RuleObject() : base( StringComparer.OrdinalIgnoreCase ) { }
	}
	internal sealed class RuleArray( Func<object> empty ) : List<object>
	{
		internal object Empty() => empty();
		internal void Resize( int count )
		{
			if ( count is < 0 or > 512 ) throw new InvalidDataException( "match array size" );
			if ( count < Count ) RemoveRange( count, Count - count );
			while ( Count < count ) Add( empty() );
		}
		internal void Expand( int index, int count )
		{
			if ( index < 0 || index > Count || count < 0 || count > 512 - Count ) throw new InvalidDataException( "match array insert" );
			for ( int i = 0; i < count; ++i ) Insert( index, empty() );
		}
	}
	internal sealed class RuleRun( RuleObject self, Func<string,RuleObject> spawnLevelRules = null )
	{
		internal RuleObject Self => self;
		internal Func<string,RuleObject> SpawnLevelRules => spawnLevelRules;
		internal bool InTimer;
		internal RuleObject Pickup;
		internal int Budget = 32768, Depth;
	}
	internal sealed class MatchMethod
	{
		internal Func<RuleRun,Slot[],object> Run;
	}
	internal readonly record struct Slot( object Value, Action<object> Write = null )
	{
		internal object Set( object value )
		{
			if ( Write == null ) throw new InvalidDataException( "match value is read-only" );
			Write( value );
			return value;
		}
	}
	sealed record MatchFrame( RuleRun Run, RuleObject Locals );
	delegate Slot MatchExpr( MatchFrame frame, RuleObject receiver );
	static Slot Field( RuleObject obj, string key )
	{
		if ( !obj.LocalFields && !obj.ContainsKey( key ) ) throw new InvalidDataException( "unbound match field " + key );
		return new( obj.GetValueOrDefault( key ), v => obj[key] = v );
	}
	static object CopyValue( RuleRun run, object value, int depth = 0 )
	{
		if ( depth > 32 || --run.Budget < 0 ) throw new InvalidDataException( "match value copy limit" );
		if ( value is RuleArray a )
		{
			var copy = new RuleArray( a.Empty );
			foreach ( var entry in a ) copy.Add( CopyValue( run, entry, depth + 1 ) );
			return copy;
		}
		if ( value is RuleObject { IsStruct: true } obj )
		{
			var copy = new RuleObject { IsStruct = true };
			foreach ( var pair in obj ) copy[pair.Key] = CopyValue( run, pair.Value, depth + 1 );
			return copy;
		}
		return value;
	}
	static int Integer( object v ) => (int)Number( v );
	static double Number( object v ) => v switch { int i => i, float f => f, double d => d, string s when double.TryParse( s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n ) => n, _ => 0 };
	static bool Truth( object v ) => v is RuleObject || Number( v ) != 0;
	static string Str( object v ) => Convert.ToString( v, CultureInfo.InvariantCulture ) ?? "";
	static object ShortString( string value ) => value.Length <= 4096 ? value : throw new InvalidDataException( "match string size" );
	static RuleArray ArrayValue( Slot slot ) => slot.Value as RuleArray ?? throw new InvalidDataException( "expected match array" );
	static MatchExpr Literal( object value ) => (_, _) => new( value );

	internal void BuildMatch( MatchMethod method, Func<string,UnrealObjectRef?,MatchMethod> link, ISet<string> referencedClasses, ISet<string> spawnedClasses )
	{
		if ( size == 0 ) throw Bad( "empty match method" );
		var instructions = new List<(byte Op, int Target, MatchExpr Eval)>();
		var classLiterals = new Dictionary<MatchExpr,string>();
		var starts = new Dictionary<int,int>();
		MatchExpr Expr() => ParseToken( Byte() );
		List<MatchExpr> Args()
		{
			var args = new List<MatchExpr>();
			while ( reader.Remaining > 0 && reader.Buffer[reader.Position] != 0x16 )
			{
				if ( args.Count == 8 ) throw Bad( "match arguments" );
				args.Add( Expr() );
			}
			Byte();
			return args;
		}
		MatchExpr ParseToken( byte op )
		{
			if ( ++depth > 48 || ++tokens > 8192 ) throw Bad( "match expression limit" );
			var value = ReadToken( op );
			depth--;
			return value;
		}
		MatchExpr ReadToken( byte op )
		{
			switch ( op )
			{
				case 0x00: case 0x01: case 0x02:
				{
					var prop = Object();
					if ( prop.IsNull ) throw Bad( "missing match field" );
					string name = prop.ObjectName;
					if ( op != 0 && prop.PackageName.ToLowerInvariant() is "engine" or "core" or "kfmod" && name.ToLowerInvariant() is not
						("class" or "outer" or "name" or "level" or "game" or "netmode" or "kflrules" or "monstercollection" or "monsterclasses" or
						"standardmonsterclasses" or "standardmonstersquads" or "shortspecialsquads" or "normalspecialsquads" or "longspecialsquads" or "pickupclasses" or "pickupweight") )
						throw Bad( "unbound match field " + prop.ObjectPath );
					return (f, r) =>
					{
						var slot = Field( op == 0 ? f.Locals : r, name );
						return f.Run.Pickup != null && op != 0 && r != f.Run.Pickup ? new( slot.Value ) : slot;
					};
				}
				case 0x0b: case 0x2a: return Literal( null );
				case 0x0f: case 0x14:
				{
					var dest = Expr(); var source = Expr();
					return (f, r) => new( dest( f, r ).Set( CopyValue( f.Run, source( f, r ).Value ) ) );
				}
				case 0x10: case 0x1a:
				{
					var index = Expr(); var array = Expr();
					return (f, r) =>
					{
						int i = Integer( index( f, r ).Value );
						var a = ArrayValue( array( f, r ) );
						if ( i < 0 || i >= 512 ) throw new InvalidDataException( "match array index" );
						return new( i < a.Count ? a[i] : a.Empty(), v =>
						{
							if ( f.Run.Pickup is { } marker && a != marker["PickupClasses"] && a != marker["PickupWeight"] )
								throw new InvalidDataException( "pickup registration writes outside its actor" );
							if ( i >= a.Count ) a.Resize( i + 1 );
							a[i] = v;
						} );
					};
				}
				case 0x12: case 0x19:
				{
					var owner = Expr(); Word(); Byte(); var member = Expr();
					return (f, r) => owner( f, r ).Value is RuleObject obj ? member( f, obj ) : default;
				}
				case 0x17: return (f, _) => new( f.Run.Self );
				case 0x0e: return Expr(); // EatString evaluates the expression and discards its result.
				case 0x18: Word(); return Expr();
				case 0x1b: case 0x1c:
				{
					UnrealObjectRef? direct = op == 0x1c ? Object() : null;
					string name = direct?.ObjectName ?? Name();
					var args = Args();
					if ( name.Equals( "AddToPackageMap", StringComparison.OrdinalIgnoreCase ) && args.Count <= 1 &&
						(direct == null || direct.Value.PackageName == "Engine") )
						return (f, r) => { if ( args.Count != 0 ) args[0]( f, r ); return default; };
					var called = link( name, direct ) ?? throw Bad( "match call " + name );
					return (f, r) => new( called.Run( f.Run, args.Select( a => a( f, r ) ).ToArray() ) );
				}
				case 0x1d: return Literal( Int() );
				case 0x1e: return Literal( Float() );
				case 0x1f:
				{
					var s = new System.Text.StringBuilder();
					for ( byte ch = Byte(); ch != 0; ch = Byte() ) { if ( s.Length >= 4096 ) throw Bad( "string literal size" ); s.Append( (char)ch ); }
					return Literal( s.ToString() );
				}
				case 0x20:
				{
					var type = Object();
					if ( type.ClassName != "Class" ) throw Bad( "non-class match object" );
					string qualified = type.PackageName + "." + type.ObjectPath;
					referencedClasses.Add( qualified );
					var constant = Literal( qualified );
					classLiterals[constant] = qualified;
					return constant;
				}
				case 0x21: return Literal( Name() );
				case 0x24: case 0x2c: return Literal( (int)Byte() );
				case 0x25: case 0x28: return Literal( 0 );
				case 0x26: case 0x27: return Literal( 1 );
				case 0x2d: return Expr();
				case 0x2e:
				{
					var type = Object(); var value = Expr();
					string target = type.ObjectName.ToLowerInvariant();
					if ( !type.PackageName.Equals( "KFMod", StringComparison.OrdinalIgnoreCase ) || target is not ("kfgametype" or "kfrandomitemspawn" or "kfrandomspawn") ) throw Bad( "match cast " + type.ObjectName );
					return (f, r) => value( f, r ).Value is RuleObject obj && obj.ContainsKey( target == "kfgametype" ? "StandardMonsterSquads" : "PickupClasses" ) ? new( obj ) : default;
				}
				case 0x36:
				{
					string name = Object().ObjectName; var source = Expr();
					return (f,r) =>
					{
						var owner = source( f, r );
						if ( owner.Value is not RuleObject { IsStruct: true } obj ) throw new InvalidDataException( "expected match struct " + name );
						var field = Field( obj, name );
						return new( field.Value, v =>
						{
							if ( f.Run.Pickup != null ) throw new InvalidDataException( "pickup registration writes external struct" );
							field.Set( v ); owner.Write?.Invoke( obj );
						} );
					};
				}
				case 0x37:
				{
					var array = Expr();
					return (f,r) =>
					{
						var a = ArrayValue( array( f,r ) );
						return new( a.Count, v =>
						{
							if ( f.Run.Pickup != null ) throw new InvalidDataException( "pickup registration resizes external array" );
							a.Resize( Integer( v ) );
						} );
					};
				}
				case 0x39:
				{
					int cast = Byte(); var arg = Expr();
					if ( cast is not (0x3a or 0x3b or 0x3c or 0x3d or 0x3e or 0x3f or 0x41 or 0x44 or 0x47 or 0x4a or 0x52 or 0x53 or 0x57) ) throw Bad( "match primitive cast " + cast );
					return (f,r) => { var v = arg( f,r ).Value; return new( cast switch { 0x52 or 0x53 or 0x57 => Str( v ), 0x3d => Integer( v ) & 255, 0x3b or 0x3e or 0x47 => Truth( v ) ? 1 : 0, 0x3c or 0x3f => Number( v ), _ => Integer( v ) } ); };
				}
				case 0x40:
				{
					var array = Expr(); var index = Expr(); var count = Expr();
					return (f,r) =>
					{
						if ( f.Run.Pickup != null ) throw new InvalidDataException( "pickup registration inserts into external array" );
						var a = ArrayValue( array( f,r ) );
						a.Expand( Integer( index( f,r ).Value ), Integer( count( f,r ).Value ) ); return default;
					};
				}
				default:
					if ( op < 0x60 ) throw Bad( $"match opcode 0x{op:X2}" );
					int native = op < 0x70 ? (op - 0x60) * 256 + Byte() : op;
					var operands = Args();
					if ( native == 278 )
					{
						if ( operands.Count == 0 || !classLiterals.TryGetValue( operands[0], out var type ) ) throw Bad( "dynamic match Spawn class" );
						spawnedClasses.Add( type );
					}
					if ( native is not (112 or 114 or 119 or 122 or 123 or 124 or 125 or 127 or 128 or 143 or 144 or 145 or 146 or 147 or 150 or 151 or 152 or 153 or 154 or 155 or 161 or 163 or 165 or 172 or 173 or 174 or 175 or 231 or 234 or 236 or 278 or 279 or 280 or 322) ) throw Bad( "match native " + native );
					return (f,r) => NativeRule( native, operands.Select( a => a( f,r ) ).ToArray(), f.Run, r );
			}
		}
		while ( address < size )
		{
			starts.Add( address, instructions.Count );
			byte op = Byte();
			int target = op is 6 or 7 ? Word() : -1;
			var eval = op switch { 0x47 or 6 => Literal( null ), 4 or 7 => Expr(), _ => ParseToken( op ) };
			instructions.Add( (op,target,eval) );
		}
		if ( address != size || instructions.Count == 0 || instructions[^1].Op != 0x47 ) throw Bad( "match script boundary" );
		reader.Skip( 3 );
		if ( (reader.ReadUInt32() & 0x400) != 0 ) throw Bad( "native match method" );
		for ( int i = 0; i < instructions.Count; i++ )
		{
			var ins = instructions[i];
			if ( ins.Target >= 0 ) instructions[i] = (ins.Op, starts.TryGetValue( ins.Target, out int to ) ? to : throw Bad( "match jump" ), ins.Eval);
		}
		var names = parameterOrder.OrderBy( p => p.Value ).Select( p => p.Key.Split( '.' )[^1] ).ToArray();
		method.Run = (run, args) =>
		{
			if ( args.Length != names.Length || ++run.Depth > 32 ) throw Bad( "match call frame" );
			var locals = new RuleObject { LocalFields = true };
			for ( int i = 0; i < names.Length; i++ ) locals[names[i]] = CopyValue( run, args[i].Value );
			var f = new MatchFrame( run, locals );
			object result = null;
			for ( int pc = 0; pc < instructions.Count; )
			{
				var ins = instructions[pc++];
				if ( --run.Budget <= 0 ) throw Bad( "match instruction limit" );
				if ( ins.Op == 0x47 ) break;
				var value = ins.Eval( f, run.Self ).Value;
				if ( ins.Op == 4 ) { result = value; break; }
				if ( ins.Op == 6 || ins.Op == 7 && !Truth( value ) ) pc = ins.Target;
			}
			for ( int i = names.Length - 1; i >= 0; i-- ) if ( formals[i].Output ) args[i].Set( locals[names[i]] );
			run.Depth--;
			return result;
		};
	}

	static Slot NativeRule( int op, Slot[] args, RuleRun run, RuleObject receiver )
	{
		object a = args.Length > 0 ? args[0].Value : null, b = args.Length > 1 ? args[1].Value : null;
		int x = Integer( a ), y = Integer( b ); string s = Str( a );
		switch ( op )
		{
			case 112: return new( ShortString( s + Str( b ) ) );
			case 114: return new( Equals( a,b ) ? 1 : 0 );
			case 119: return new( !Equals( a,b ) ? 1 : 0 );
			case 122: case 123: case 124:
				bool equal = string.Equals( s, Str( b ), op == 124 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal );
				return new( (op == 123 ? !equal : equal) ? 1 : 0 );
			case 125: return new( s.Length );
			case 127: int start = Math.Clamp( y, 0, s.Length ); return new( s.Substring( start, args.Length < 3 ? s.Length - start : Math.Clamp( Integer( args[2].Value ), 0, s.Length - start ) ) );
			case 128: return new( s[..Math.Clamp( y, 0, s.Length )] );
			case 143: return new( -x );
			case 144: return new( x * y );
			case 145: return new( y == 0 ? 0 : (int)((long)x / y) );
			case 146: return new( x + y );
			case 147: return new( x - y );
			case 150: return new( x < y ? 1 : 0 );
			case 151: return new( x > y ? 1 : 0 );
			case 152: return new( x <= y ? 1 : 0 );
			case 153: return new( x >= y ? 1 : 0 );
			case 154: return new( x == y ? 1 : 0 );
			case 155: return new( x != y ? 1 : 0 );
			case 161: return new( args[0].Set( x + y ) );
			case 163: return new( args[0].Set( x + 1 ) );
			case 165: args[0].Set( x + 1 ); return new( x );
			case 172: return new( Number( b ) == 0 ? 0 : Number( a ) / Number( b ) );
			case 173: return new( Number( b ) == 0 ? 0 : Number( a ) % Number( b ) );
			case 174: return new( Number( a ) + Number( b ) );
			case 175: return new( Number( a ) - Number( b ) );
			case 231: return default; // Log has no match-state effect.
			case 234: return new( s[(s.Length - Math.Clamp( y, 0, s.Length ))..] );
			case 236: return new( ((char)x).ToString() );
			case 278:
				if ( run.Pickup != null || args.Skip( 1 ).Any( v => v.Value != null ) || a is not string cls || run.SpawnLevelRules == null )
					throw new InvalidDataException( "unbound match Spawn" );
				return new( run.SpawnLevelRules( cls ) );
			case 279:
				if ( run.Pickup != null ) throw new InvalidDataException( "actor destruction during pickup registration" );
				receiver["$destroyed"] = 1; return new( 1 );
			case 280:
				if ( run.Pickup != null || run.InTimer || Truth( b ) || !double.IsFinite( Number( a ) ) ) throw new InvalidDataException( "unsupported match timer" );
				run.Self["$timer"] = Number( a ); return default;
			case 322: return new( args[0].Set( ShortString( s + Str( b ) ) ) );
			default: throw new InvalidDataException( "match native " + op );
		}
	}
}
