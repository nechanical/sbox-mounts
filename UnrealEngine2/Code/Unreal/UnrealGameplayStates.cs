using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2.Unreal;

/// <summary>Immutable state definitions. The owning weapon or pawn holds its state, instruction pointer and wait.</summary>
internal sealed class UnrealGameplayStates
{
	internal sealed record State( string Name, UnrealGameplayFunction Code, Dictionary<string, ScriptFunction> Events, State Parent );
	readonly List<State> states = new();
	readonly List<UnrealGameplayFunction> bodies = new();
	readonly Dictionary<string,int> names = new( StringComparer.OrdinalIgnoreCase );
	int automatic;

	internal void Add( State state )
	{
		states.Add( state );
		for ( var node = state; node != null; node = node.Parent )
			if ( !bodies.Contains( node.Code ) ) bodies.Add( node.Code );
		names.Add( state.Name, states.Count );
		if ( automatic == 0 && state.Code.Automatic ) automatic = states.Count;
	}

	internal void Bind( Dictionary<string, ScriptFunction> functions, string initialState, bool controller = false )
	{
		if ( states.Count == 0 ) return;
		if ( !string.IsNullOrEmpty( initialState ) && names.TryGetValue( initialState, out var initial ) ) automatic = initial;
		var globals = new Dictionary<string, ScriptFunction>( functions, StringComparer.OrdinalIgnoreCase );
		foreach ( string hook in globals.Keys.Concat( states.SelectMany( s => s.Events.Keys ) ).Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			if ( hook.ToLowerInvariant() is "beginstate" or "endstate" || hook.StartsWith( "Fire.", StringComparison.OrdinalIgnoreCase )
				|| hook.StartsWith( "AnimNotify.", StringComparison.OrdinalIgnoreCase ) ) continue;
			functions[hook] = (v, call) => Dispatch( hook, v, call );
			if ( !globals.ContainsKey( hook ) )
				functions["$has." + hook] = (v, _) => Active( v )?.Events.ContainsKey( hook ) == true ? 1 : 0;
		}
		functions["$StateTick"] = (v, call) => Dispatch( "$StateTick", v, call );
		if ( controller && names.ContainsKey( "Scripting" ) ) functions["$SequenceTick"] = functions["$StateTick"];

		float Dispatch( string hook, Dictionary<string,float> v, Func<string,string,float> host )
		{
			int transitions = 0;
			bool inGlobalTick = false;
			float Call( string action, string argument )
			{
				switch ( action )
				{
					case "releasecontroller":
						Enter( 0, "begin" );
						v["$released"] = 1;
						return 0;
					case "statelabel":
						for ( var node = Active( v ); node != null; node = node.Parent )
						{
							if ( !node.Code.Labels.TryGetValue( argument, out int dest ) ) continue;
							v["$body"] = bodies.IndexOf( node.Code );
							v["$pc"] = dest;
							return 1;
						}
						v["$pc"] = -1;
						return 0;
					case "gotostate":
						int split = argument.IndexOf( '/' );
						string name = argument[..split], label = argument[(split + 1)..];
						if ( name.Length == 0 ) Enter( (int)v.GetValueOrDefault( "$state" ), label );
						else if ( name == "none" ) Enter( 0, label );
						else if ( name == "auto" ) Enter( automatic, label );
						else if ( names.TryGetValue( name, out var next ) ) Enter( next, label );
						else if ( controller ) { Enter( 0, label ); v["$released"] = 1; host( "unboundstate", name ); }
						return 0;
					case "isinstate":
						var state = Active( v );
						if ( state == null ) return argument == "none" ? 1 : 0;
						for ( ; state != null; state = state.Parent )
							if ( state.Name.Equals( argument, StringComparison.OrdinalIgnoreCase ) ) return 1;
						return 0;
					case "global.tick":
						if ( inGlobalTick )
						{
							if ( v.TryAdd( "$scriptfault", 1 ) ) Log.Warning( "Recursive global Tick" );
							return 0;
						}
						inGlobalTick = true;
						try { return globals.TryGetValue( "Tick", out var tick ) ? tick( v, Call ) : 0; }
						finally { inGlobalTick = false; }
					default: return host( action, argument );
				}
			}
			void SetPc( int pc )
			{
				v["$pc"] = pc;
				v["$wait"] = 0;
				v["$generation"] = (v.GetValueOrDefault( "$generation" ) + 1) % 65536;
			}
			void Enter( int next, string label )
			{
				if ( ++transitions > 16 ) return;
				int old = (int)v.GetValueOrDefault( "$state" );
				if ( old != next && old > 0 && v.GetValueOrDefault( "$ending" ) == 0 &&
					(states[old - 1].Events.TryGetValue( "EndState", out var end ) || controller && globals.TryGetValue( "EndState", out end )) )
				{
					float generation = v.GetValueOrDefault( "$generation" );
					v["$ending"] = 1;
					try { end( v, Call ); } finally { v["$ending"] = 0; }
					if ( v.GetValueOrDefault( "$generation" ) != generation ) return;
				}
				if ( controller && old != next ) { v.Remove( "$disabled.tick" ); v.Remove( "$disabled.timer" ); }
				v["$state"] = next;
				var state = Active( v );
				SetPc( -1 );
				for ( var node = state; node != null; node = node.Parent )
				{
					if ( !node.Code.Labels.TryGetValue( label, out int pc ) ) continue;
					v["$body"] = bodies.IndexOf( node.Code );
					v["$pc"] = pc;
					break;
				}
				if ( old != next && state != null && (state.Events.TryGetValue( "BeginState", out var begin ) || controller && globals.TryGetValue( "BeginState", out begin )) ) begin( v, Call );
			}

			if ( controller && v.GetValueOrDefault( "$released" ) != 0 ) return 0;
			if ( controller && v.Remove( "$maprestart" ) && names.TryGetValue( "Scripting", out var scripting ) ) Enter( scripting, "begin" );
			if ( !v.ContainsKey( "$state" ) )
			{
				Enter( automatic, "begin" );
				if ( controller && globals.TryGetValue( "Possess", out var possess ) )
				{
					float saved = v.GetValueOrDefault( "$argument" );
					v["$argument"] = v.GetValueOrDefault( "pawn" );
					try { possess( v, Call ); } finally { v["$argument"] = saved; }
				}
			}
			var active = Active( v );
			if ( hook == "$StateTick" )
			{
				if ( controller && v.GetValueOrDefault( "$timerrate" ) > 0 && v.GetValueOrDefault( "level.timeseconds" ) >= v.GetValueOrDefault( "$timerdue" ) )
				{
					if ( v.GetValueOrDefault( "$timerloop" ) == 0 ) v["$timerrate"] = 0;
					else v["$timerdue"] = v.GetValueOrDefault( "level.timeseconds" ) + v["$timerrate"];
					if ( active?.Code.Ignores( "Timer" ) != true && v.GetValueOrDefault( "$disabled.timer" ) == 0 &&
						(active?.Events.TryGetValue( "Timer", out var timer ) == true || globals.TryGetValue( "Timer", out timer )) ) timer( v, Call );
					active = Active( v );
				}
				if ( controller && v.GetValueOrDefault( "$released" ) != 0 ) return 0;
				if ( active?.Code.Ignores( "Tick" ) != true && v.GetValueOrDefault( "$disabled.tick" ) == 0 &&
					(active?.Events.TryGetValue( "Tick", out var tick ) == true || globals.TryGetValue( "Tick", out tick )) ) tick( v, Call );
				active = Active( v );
				if ( active == null || v.GetValueOrDefault( "$pc", -1 ) < 0 ) return 0;
				if ( v.GetValueOrDefault( "$wait" ) == 1 && v.GetValueOrDefault( "level.timeseconds" ) < v.GetValueOrDefault( "$wake" ) ) return 0;
				if ( v.GetValueOrDefault( "$wait" ) == 2 )
				{
					v["$animchannel"] = v.GetValueOrDefault( "$waitchannel" );
					if ( host( "animationfinished", "" ) == 0 ) return 0;
				}
				if ( v.GetValueOrDefault( "$wait" ) == 3 && host( "movementfinished", "" ) == 0 ) return 0;
				v["$wait"] = 0;
				for ( int redirects = 0; redirects < 16; redirects++ )
				{
					v.Remove( "$relabel" );
					float result = bodies[(int)v["$body"]].Body( v, Call );
					if ( !v.ContainsKey( "$relabel" ) ) return result;
				}
				v["$pc"] = -1;
				return 0;
			}
			return active?.Events.TryGetValue( hook, out var fn ) == true || globals.TryGetValue( hook, out fn )
				? fn( v, Call ) : host( "super." + hook.ToLowerInvariant(), "" );
		}
	}

	State Active( Dictionary<string,float> v )
	{
		int id = (int)v.GetValueOrDefault( "$state", automatic );
		return id == 0 ? null : states[id - 1];
	}
}
