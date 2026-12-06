using System.Collections.Concurrent;
using System.IO;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;
using ActionProgram = System.Func<string,System.Collections.Generic.Dictionary<string,float>,System.Func<string,string,float>,float>;

namespace UnrealEngine2;

public sealed partial class KillingFloorMount
{
	// Resolve only an export from an indexed package. Delegates stay inside the host process.
	public Func<string, int, ActionProgram> MapActionCompiler => CompileMapAction;

	static readonly string[] ActionHooks = ["postbeginplay", "reset", "getscript", "initactionfor", "actioncompleted",
		"proceedtonextaction", "startssection", "endssection", "completewhentimer", "completewhentriggered",
		"waitforplayer", "getdistance", "tickedaction", "stillticking", "completeonanim"];
	readonly ConcurrentDictionary<UnrealPackage, ILookup<int, UnrealExport>> _actionMembers = new();

	ActionProgram CompileMapAction( string source, int index )
	{
		var pkg = IndexedPackage( source ) ?? throw new InvalidDataException( "Missing action package " + source );
		var placed = pkg.ResolveRef( index ).LocalExport;
		if ( placed == null || !TryResolveObject( pkg, pkg.ResolveRef( placed.ClassIndex ), ".u", out var owner, out var cls, "Class" ) )
			throw new InvalidDataException( "Missing action class" );

		var loader = CreateVmLoader();
		var actionCls = loader.LoadClass( owner, cls );
		if ( actionCls == null || !actionCls.IsA( "ScriptedAction" ) )
			throw new InvalidDataException( "Class does not inherit Gameplay.ScriptedAction" );

		// Pre-compile declared action hooks so malformed bytecode fails cleanly during compilation.
		var hookErrors = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var hookKey in ActionHooks )
		{
			var fn = actionCls.FindMethod( hookKey );
			if ( fn?.Export == null ) continue;
			try { UeScriptCompiler.CompileFunction( fn ); }
			catch ( Exception e ) when ( e is IOException or InvalidDataException or EndOfStreamException )
			{
				hookErrors[hookKey] = cls.ObjectName + "." + hookKey + ": " + e.Message;
			}
		}

		var cooked = pkg.ReadObjectHeader( pkg.CreateExportReader( placed ), placed );
		var vm = new UeScriptVm( loader );
		var actionObj = vm.CreateObject( actionCls, placed.ObjectName );
		loader.ApplyUnrealProperties( actionObj.Fields, actionCls.PropertyTemplates, cooked, pkg, actionCls.ArrayElementTypes );

		// Snapshot initial fields so $init resets the action cleanly across rounds/restarts.
		var initialFields = new Dictionary<string, UeValue>( StringComparer.OrdinalIgnoreCase );
		int copyBudget = 16384;
		foreach ( var (k, v) in actionObj.Fields )
			initialFields[k] = v.DeepCopy( ref copyBudget );

		var controller = vm.CreateObject( loader.FindClass( "Gameplay.ScriptedController" ), "ScriptedController0" );
		var sequence = vm.CreateObject( loader.FindClass( "Gameplay.ScriptedSequence" ), "ScriptedSequence0" );
		var pawn = vm.CreateObject( loader.FindClass( "Engine.Pawn" ), "Pawn0" );
		controller.SetField( "SequenceScript", UeValue.FromObject( sequence ) );
		controller.SetField( "Pawn", UeValue.FromObject( pawn ) );
		controller.SetField( "CurrentAction", UeValue.FromObject( actionObj ) );

		// Name intern table for host callers that exchange UE2 FName ids via the float dictionary.
		var nameIds = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var names = new List<string> { "" };
		int Intern( string text )
		{
			if ( string.IsNullOrEmpty( text ) || text.Equals( "None", StringComparison.OrdinalIgnoreCase ) ) return 0;
			if ( nameIds.TryGetValue( text, out int id ) ) return id;
			names.Add( text );
			return nameIds[text] = names.Count - 1;
		}
		string NameText( float id ) => id >= 0 && id < names.Count ? names[(int)id] : "";

		return (method, values, call) =>
		{
			if ( method == "$init" )
			{
				actionObj.Fields.Clear();
				int b = 16384;
				foreach ( var (k, v) in initialFields )
					actionObj.Fields[k] = v.DeepCopy( ref b );
				foreach ( var (k, v) in actionObj.Fields )
				{
					string lk = k.ToLowerInvariant();
					if ( v.Kind is UeValueKind.Int or UeValueKind.Byte or UeValueKind.Bool or UeValueKind.Float )
						values[lk] = v.AsFloat();
					else if ( v.Kind == UeValueKind.Name )
						values[lk] = Intern( v.AsName() );
				}
				return 0f;
			}
			if ( method.StartsWith( "$name.", StringComparison.Ordinal ) )
				return Intern( method[6..] );

			if ( hookErrors.TryGetValue( method, out var err ) )
				throw new InvalidDataException( err );

			if ( values.TryGetValue( "$tag", out float tagId ) )
				controller.SetField( "Tag", UeValue.FromName( NameText( tagId ) ) );
			if ( values.TryGetValue( "$sequencetag", out float seqTagId ) )
				sequence.SetField( "Tag", UeValue.FromName( NameText( seqTagId ) ) );

			vm.OnHostCall = (cbName, cbTarget, cbArgs) =>
			{
				string keyLower = cbName.ToLowerInvariant();
				switch ( keyLower )
				{
					case "triggerevent":
					case "untriggerevent":
					{
						string tag = cbArgs.Length > 0 ? cbArgs[0].Value.AsName() : "";
						return UeValue.FromFloat( call( keyLower, tag ) );
					}
					case "settimer":
					{
						values["$interval"] = cbArgs.Length > 0 ? cbArgs[0].Value.AsFloat() : 0f;
						values["$loop"] = cbArgs.Length > 1 && cbArgs[1].Value.AsBool() ? 1f : 0f;
						return UeValue.FromFloat( call( "settimer", "" ) );
					}
					case "checkifnearplayer":
					{
						values["$distance"] = cbArgs.Length > 0 ? cbArgs[0].Value.AsFloat() : 0f;
						return UeValue.FromFloat( call( "checkifnearplayer", "" ) );
					}
					case "getinstigator":
						return UeValue.FromFloat( call( "instigator", "" ) );
					case "sectionend":
					case "proceedtosectionend":
						return UeValue.FromFloat( call( "sectionend", "" ) );
					case "setwalking":
						return UeValue.FromFloat( call( "setwalking", cbArgs.Length > 0 && cbArgs[0].Value.AsBool() ? "1" : "0" ) );
					default:
						return UeValue.Null;
				}
			};

			string prevTag = controller.GetField( "Tag" ).AsName();
			int prevActionNum = controller.GetField( "ActionNum" ).AsInt();

			var vmArgs = method.ToLowerInvariant() is "initactionfor" or "stillticking" or "waitforplayer" or "getdistance" or "getscript"
				? new[] { new UeSlot( UeValue.FromObject( controller ) ) }
				: Array.Empty<UeSlot>();

			var res = vm.Call( actionObj, method, vmArgs );

			string newTag = controller.GetField( "Tag" ).AsName();
			if ( !string.Equals( prevTag, newTag, StringComparison.OrdinalIgnoreCase ) )
			{
				values["$tag"] = Intern( newTag );
				call( "tag", newTag );
			}
			int newActionNum = controller.GetField( "ActionNum" ).AsInt();
			if ( newActionNum != prevActionNum )
			{
				values["$write"] = newActionNum;
				call( "write.actionnum", "" );
			}

			return res.Kind == UeValueKind.Bool ? (res.AsBool() ? 1f : 0f) : res.AsFloat();
		};
	}
}
