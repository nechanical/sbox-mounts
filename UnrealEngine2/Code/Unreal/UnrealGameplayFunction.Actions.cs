using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>, System.Func<string,string,float>, float>;

namespace UnrealEngine2.Unreal;

internal sealed partial class UnrealGameplayFunction
{
	internal sealed class ActionNames
	{
		readonly Dictionary<string,int> ids = new( StringComparer.OrdinalIgnoreCase );
		readonly List<string> names = [""];
		public int Intern( string name )
		{
			if ( string.IsNullOrEmpty( name ) || name.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) return 0;
			if ( ids.TryGetValue( name, out int id ) ) return id;
			names.Add( name );
			return ids[name] = names.Count - 1;
		}
		public string Text( float id ) => id >= 0 && id < names.Count ? names[(int)id] : "";
	}

	readonly ActionNames actionNames;

	internal static ScriptFunction DecodeAction( UnrealPackage pkg, UnrealExport fn, IReadOnlyDictionary<string,float> fields,
		Func<string, UnrealObjectRef?, int, ScriptFunction> linker, ActionNames names )
		=> new UnrealGameplayFunction( pkg, fn, false, fields, linker, false, null, names ).Build();

	// An action UObject and its controller, sequence and pawn have distinct identities.
	// Context bytecode skips both the method and its arguments when evaluated on None.
	Expr ActionMember( Expr owner )
	{
		int op = Byte();
		if ( op == 0x2d ) return ActionMember( owner );
		if ( op == 0x19 )
		{
			var nested = ActionMember( owner ); Word(); Byte();
			return ActionMember( nested );
		}
		if ( op == 0x01 )
		{
			var field = Object();
			string key = field.ObjectName.ToLowerInvariant();
			if ( key is not ("pawn" or "instigator" or "sequencescript" or "currentaction" or "actionnum" or "tag" or "health" or "biswalking") )
				throw Bad( "action actor field " + field.ObjectPath );
			return new( f =>
			{
				int id = (int)owner.Read( f );
				if ( id == 0 ) return 0;
				if ( key == "tag" ) return id switch
				{
					4 => f.Values["$sequencetag"], 3 => f.Values.GetValueOrDefault( "$tag" ),
					_ => throw Bad( "unbound actor tag" )
				};
				return f.Call( "read." + key, id.ToString() );
			}, Assign: key is "actionnum" or "tag" or "currentaction" ? (f, n) =>
			{
				if ( owner.Read( f ) != 3 ) return 0;
				if ( key == "tag" ) { f.Values["$tag"] = n; return f.Call( "tag", actionNames.Text( n ) ); }
				f.Values["$write"] = n;
				return f.Call( "write." + key, "" );
			} : null );
		}
		string name = op switch
		{
			0x1b => Name(), 0x1c => Object().ObjectName.ToLowerInvariant(),
			0x61 when Byte() == 24 => "settimer", // native(280) Actor.SetTimer
			_ => throw Bad( $"action context opcode 0x{op:X2}" )
		};
		var args = Arguments().Select( a => Value( a ).Read ).ToArray();
		switch ( name )
		{
			case "checkifnearplayer" when args.Length == 1:
				return new( f => { if ( owner.Read( f ) != 3 ) return 0; f.Values["$distance"] = args[0]( f ); return f.Call( name, "" ); } );
			case "getinstigator" when args.Length == 0:
				return new( f => owner.Read( f ) == 3 ? f.Call( "instigator", "" ) : 0 );
			case "triggerevent" or "untriggerevent" when args.Length == 3:
				return new( f =>
				{
					if ( owner.Read( f ) == 0 ) return 0;
					var tag = actionNames.Text( args[0]( f ) );
					var other = args[1]( f ); var instigator = args[2]( f );
					f.Values["$other"] = other; f.Values["$instigator"] = instigator;
					return f.Call( name, tag );
				} );
			case "settimer" when args.Length == 2:
				return new( f =>
				{
					if ( owner.Read( f ) != 3 ) return 0;
					var interval = args[0]( f ); var loop = args[1]( f );
					f.Values["$interval"] = interval; f.Values["$loop"] = loop;
					return f.Call( name, "" );
				} );
			case "setwalking" when args.Length == 1:
				return new( f => owner.Read( f ) == 5 ? f.Call( name, args[0]( f ) != 0 ? "1" : "0" ) : 0 );
			default: throw Bad( "action actor call " + name );
		}
	}
}
