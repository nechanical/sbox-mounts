using ScriptFunction = System.Func<System.Collections.Generic.Dictionary<string,float>, System.Func<string,string,float>, float>;

namespace UnrealEngine2.Unreal;

internal sealed partial class UnrealGameplayFunction
{
	internal delegate LinkedMethod Resolver( string name, UnrealObjectRef? direct );
	internal sealed record Parameter( string Type, bool Optional, bool Output );
	internal sealed class LinkedMethod( Parameter[] parameters )
	{
		internal readonly Parameter[] Parameters = parameters;
		internal Func<Frame, float[], float> Run;
	}
	internal sealed class Execution
	{
		internal int Remaining = 2048;
		internal int Depth;
	}
	sealed class ExecutionLimit( string method, int offset ) : Exception( $"{method} +{offset}: script execution limit" );

	readonly int functionOwner;
	readonly List<Parameter> formals = new();
	internal readonly LinkedMethod Method;
	static string ArgumentKey( int index ) => index == 0 ? "$argument" : "$argument" + index;

	// Only engine entry points cross the dictionary ABI. Script-to-script calls have their
	// own arguments and locals and share the current dispatch's instruction budget.
	internal float AsHook( Dictionary<string,float> values, Func<string,string,float> host )
	{
		var actual = formals.Count == 0 ? Array.Empty<float>() : new float[formals.Count];
		for ( int i = 0; i < actual.Length; i++ ) actual[i] = values.GetValueOrDefault( ArgumentKey( i ) );
		try
		{
			var result = Method.Run( new Frame( values, host, Array.Empty<float>(), new Execution() ), actual );
			for ( int i = 0; i < actual.Length; i++ )
				if ( formals[i].Output ) values[ArgumentKey( i )] = actual[i];
			return result;
		}
		catch ( ExecutionLimit e ) when ( actionNames == null )
		{
			if ( values.TryAdd( "$scriptfault", 1 ) ) Log.Warning( e.Message );
			if ( stateCode ) values["$pc"] = -1;
			return 0;
		}
	}

	Expr InvokeScript( LinkedMethod method, List<Expr> arguments )
	{
		var formal = method.Parameters;
		if ( arguments.Count > formal.Length ) throw Bad( "too many function arguments" );
		var inputs = new Func<Frame,float>[formal.Length];
		var outputs = new Func<Frame,float,float>[formal.Length];
		for ( int i = 0; i < formal.Length; i++ )
		{
			var param = formal[i];
			if ( i >= arguments.Count || arguments[i] == Omitted )
			{
				if ( !param.Optional ) throw Bad( "missing function argument " + (i + 1) );
				continue;
			}
			if ( param.Type is not ("IntProperty" or "FloatProperty" or "ByteProperty" or "BoolProperty" or "ObjectProperty")
				&& !(param.Type == "NameProperty" && actionNames != null) )
				throw Bad( "function parameter type " + param.Type );
			inputs[i] = Value( arguments[i] ).Read;
			if ( param.Output )
			{
				if ( arguments[i].Assign != null ) throw Bad( "out argument needs a stable variable" );
				outputs[i] = Writer( arguments[i] );
			}
		}
		int offset = address;
		return new( frame =>
		{
			if ( frame.Execution.Depth >= 32 ) throw new ExecutionLimit( hook, offset );
			var actual = formal.Length == 0 ? Array.Empty<float>() : new float[formal.Length];
			for ( int i = 0; i < actual.Length; i++ )
				if ( inputs[i] != null ) actual[i] = inputs[i]( frame );
			frame.Execution.Depth++;
			try
			{
				float result = method.Run( frame, actual );
				// KF1 UCC copies out parameters back in reverse order when actuals alias.
				for ( int i = actual.Length - 1; i >= 0; i-- ) outputs[i]?.Invoke( frame, actual[i] );
				return result;
			}
			finally { frame.Execution.Depth--; }
		} );
	}
}
