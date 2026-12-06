using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NumVec3 = System.Numerics.Vector3;

namespace UnrealEngine2.Unreal.Vm;

/// <summary>
/// Resolves UE2 UClass metadata, defaults, properties, functions, and states from loaded packages.
/// Supports lazy compilation of function/state bytecode on first execution or explicit validation.
/// </summary>
public sealed class UeScriptPackageLoader
{
	public delegate bool ClassResolver( UnrealPackage requester, UnrealObjectRef reference, out UnrealPackage owner, out UnrealExport export );

	readonly ClassResolver _resolver;
	readonly Dictionary<string, UeClass> _classes = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, UeClass> _byShortName = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<UnrealPackage, ILookup<int, UnrealExport>> _memberIndex = new();
	readonly Dictionary<string, UeFunction> _functionsByQualified = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, List<(char Prefix, string Key, int? Index, string Value)>> _iniSections = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _loadingParents = new( StringComparer.OrdinalIgnoreCase );

	public UeScriptPackageLoader( ClassResolver resolver )
	{
		_resolver = resolver;
		RegisterBuiltinStubClasses();
	}

	void RegisterBuiltinStubClasses()
	{
		// Minimal fallback hierarchy in case Core/Engine/KFMod packages are not loaded (e.g., synthetic unit tests).
		var obj = EnsureSyntheticClass( "Core", "Object", null );
		var actor = EnsureSyntheticClass( "Engine", "Actor", obj );
		var info = EnsureSyntheticClass( "Engine", "Info", actor );
		EnsureSyntheticClass( "Engine", "LevelInfo", info );
		EnsureSyntheticClass( "Engine", "GameInfo", info );
		EnsureSyntheticClass( "Engine", "Mutator", info );
		EnsureSyntheticClass( "Engine", "Pawn", actor );
		EnsureSyntheticClass( "Engine", "Controller", actor );
		EnsureSyntheticClass( "Engine", "Triggers", actor );
		EnsureSyntheticClass( "Engine", "Trigger", actor );
		EnsureSyntheticClass( "Engine", "Keypoint", actor );
		EnsureSyntheticClass( "Engine", "Inventory", actor );
		EnsureSyntheticClass( "Engine", "Pickup", actor );
		EnsureSyntheticClass( "Gameplay", "ScriptedAction", obj );
		EnsureSyntheticClass( "Gameplay", "LatentScriptedAction", _classes["Gameplay.ScriptedAction"] );
		EnsureSyntheticClass( "Gameplay", "ScriptedSequence", actor );
		EnsureSyntheticClass( "Gameplay", "ScriptedController", _classes["Engine.Controller"] );
		EnsureSyntheticClass( "KFMod", "KFGameType", _classes["Engine.GameInfo"] );
		EnsureSyntheticClass( "KFMod", "KFLevelRules", info );
		EnsureSyntheticClass( "KFMod", "KFMonster", _classes["Engine.Pawn"] );
		EnsureSyntheticClass( "KFMod", "KFHumanPawn", _classes["Engine.Pawn"] );
		EnsureSyntheticClass( "KFMod", "KFRandomItemSpawn", actor );
		EnsureSyntheticClass( "KFMod", "KFRandomSpawn", actor );
	}

	public UeClass EnsureSyntheticClass( string packageName, string objectName, UeClass super )
	{
		string q = $"{packageName}.{objectName}";
		if ( _classes.TryGetValue( q, out var existing ) ) return existing;
		var cls = new UeClass( packageName, objectName ) { Super = super };
		_classes[q] = cls;
		_byShortName.TryAdd( objectName, cls );
		return cls;
	}

	public UeClass FindClass( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) return null;
		name = name.Trim();
		if ( _classes.TryGetValue( name, out var c ) ) return c;
		if ( _byShortName.TryGetValue( name, out c ) ) return c;

		int dot = name.IndexOf( '.' );
		if ( dot > 0 && _resolver != null )
		{
			var reference = new UnrealObjectRef
			{
				PackageName = name[..dot],
				ObjectName = name[(dot + 1)..],
				ObjectPath = name[(dot + 1)..],
				ClassName = "Class"
			};
			if ( _resolver( null, reference, out var pkg, out var exp ) )
				return LoadClass( pkg, exp );
		}
		return null;
	}

	public UeClass ResolveClass( UnrealPackage requester, UnrealObjectRef reference )
	{
		if ( reference.IsNull ) return null;
		string qualified = string.IsNullOrEmpty( reference.PackageName )
			? reference.ObjectName
			: $"{reference.PackageName}.{reference.ObjectName}";
		if ( _classes.TryGetValue( qualified, out var cached ) && cached.SourceExport != null )
			return cached;
		if ( _resolver != null && _resolver( requester, reference, out var pkg, out var exp ) )
			return LoadClass( pkg, exp );
		return cached ?? FindClass( qualified );
	}

	public UeClass LoadClass( UnrealPackage pkg, UnrealExport exp )
	{
		if ( pkg == null || exp == null ) return null;
		string qualified = $"{pkg.PackageName}.{exp.ObjectName}";
		if ( _classes.TryGetValue( qualified, out var existing ) && existing.SourceExport == exp )
			return existing;

		var cls = new UeClass( pkg.PackageName, exp.ObjectName )
		{
			SourcePackage = pkg,
			SourceExport = exp
		};
		if ( _loadingParents.Count >= 128 || !_loadingParents.Add( qualified ) )
			throw new UeScriptException( $"Invalid superclass chain for {qualified}" );
		try
		{
			if ( exp.SuperIndex != 0 )
			{
				var superRef = pkg.ResolveRef( exp.SuperIndex );
				cls.Super = ResolveClass( pkg, superRef )
					?? FindClass( $"{superRef.PackageName}.{superRef.ObjectName}" )
					?? FindClass( superRef.ObjectName );
			}
		}
		finally { _loadingParents.Remove( qualified ); }

		// Class defaults may refer to this class. Publish its identity while those values are decoded.
		_byShortName.TryGetValue( exp.ObjectName, out var previousShortName );
		_classes[qualified] = cls;
		_byShortName[exp.ObjectName] = cls;
		try
		{
			PopulateClass( cls, pkg, exp );
		}
		catch
		{
			if ( existing != null ) _classes[qualified] = existing;
			else _classes.Remove( qualified );
			if ( previousShortName != null ) _byShortName[exp.ObjectName] = previousShortName;
			else _byShortName.Remove( exp.ObjectName );
			throw;
		}

		foreach ( var fn in cls.Methods.Values ) _functionsByQualified[fn.QualifiedName] = fn;
		foreach ( var state in cls.States.Values )
			foreach ( var fn in state.Methods.Values ) _functionsByQualified[fn.QualifiedName] = fn;
		return cls;
	}

	void PopulateClass( UeClass cls, UnrealPackage pkg, UnrealExport exp )
	{
		// Copy inherited defaults & templates first so child overrides win.
		if ( cls.Super != null )
		{
			int budget = 16384;
			foreach ( var (k, v) in cls.Super.Defaults )
				cls.Defaults[k] = v.DeepCopy( ref budget );
			foreach ( var (k, factory) in cls.Super.PropertyTemplates )
				cls.PropertyTemplates[k] = factory;
			foreach ( var (k, meta) in cls.Super.ArrayElementTypes )
				cls.ArrayElementTypes[k] = meta;
		}

		var members = GetMembers( pkg );
		foreach ( var member in members[exp.Index + 1] )
		{
			if ( member.ClassName == "Function" )
			{
				var fn = ReadFunctionHeader( cls, pkg, member );
				cls.Methods[fn.Name] = fn;
			}
			else if ( member.ClassName == "State" )
			{
				var st = ReadStateHeader( cls, pkg, member, members );
				cls.States[st.Name] = st;
			}
			else if ( member.ClassName.EndsWith( "Property", StringComparison.Ordinal ) )
			{
				var factory = CreatePropertyTemplate( pkg, member, out var arrayElem );
				if ( factory != null ) cls.PropertyTemplates[member.ObjectName] = factory;
				if ( arrayElem.HasValue ) cls.ArrayElementTypes[member.ObjectName] = arrayElem.Value;
			}
		}

		// Parse class defaults (from UClass defaultproperties block).
		var rawDefaults = UnrealActorClass.ReadDefaults( pkg, exp, out uint classFlags );
		cls.ClassFlags = classFlags;
		ApplyUnrealProperties( cls.Defaults, cls.PropertyTemplates, rawDefaults, pkg, cls.ArrayElementTypes );

		// Apply any loaded .ini config overrides for [Package.Class].
		ApplyConfigOverrides( cls );
	}

	public UeFunction ResolveFunction( UnrealPackage requester, UnrealObjectRef reference )
	{
		if ( reference.IsNull ) return null;
		string q = $"{reference.PackageName}.{reference.ObjectPath}";
		if ( _functionsByQualified.TryGetValue( q, out var fn ) ) return fn;

		// Try loading the owning class first.
		int dot = reference.ObjectPath?.IndexOf( '.' ) ?? -1;
		if ( dot > 0 )
		{
			string className = reference.ObjectPath[..dot];
			var cls = FindClass( $"{reference.PackageName}.{className}" );
			if ( cls != null && _functionsByQualified.TryGetValue( q, out fn ) ) return fn;
			if ( cls != null )
			{
				// Might be a state function (Class.State.Func) or class method (Class.Func).
				string rest = reference.ObjectPath[(dot + 1)..];
				int dot2 = rest.IndexOf( '.' );
				if ( dot2 > 0 )
				{
					string stateName = rest[..dot2];
					string funcName = rest[(dot2 + 1)..];
					if ( cls.States.TryGetValue( stateName, out var st ) && st.Methods.TryGetValue( funcName, out fn ) )
						return fn;
				}
				else if ( cls.Methods.TryGetValue( rest, out fn ) )
					return fn;
			}
		}

		if ( reference.LocalExport is { ClassName: "Function" } localFn )
		{
			var ownerExp = requester?.ResolveRef( localFn.PackageIndex ).LocalExport;
			UeClass ownerCls = ownerExp != null && ownerExp.ClassIndex == 0 ? LoadClass( requester, ownerExp ) : null;
			return ReadFunctionHeader( ownerCls, requester, localFn );
		}
		return null;
	}

	ILookup<int, UnrealExport> GetMembers( UnrealPackage pkg )
	{
		if ( !_memberIndex.TryGetValue( pkg, out var lookup ) )
			_memberIndex[pkg] = lookup = pkg.Exports.ToLookup( e => e.PackageIndex );
		return lookup;
	}

	UeFunction ReadFunctionHeader( UeClass ownerClass, UnrealPackage pkg, UnrealExport exp )
	{
		return new UeFunction
		{
			OwnerClass = ownerClass,
			Name = exp.ObjectName,
			QualifiedName = $"{pkg.PackageName}.{exp.FullName}",
			Package = pkg,
			Export = exp
		};
	}

	internal void EnsureFunctionMetadata( UeFunction fn )
	{
		if ( fn == null || fn.MetadataLoaded || fn.Package == null || fn.Export == null ) return;
		fn.MetadataLoaded = true;
		var pkg = fn.Package;
		var exp = fn.Export;
		try
		{
			var r = pkg.CreateExportReader( exp );
			pkg.ReadObjectHeader( r, exp );
			for ( int i = 0; i < 3; i++ ) r.ReadCompactIndex(); // Super, Next, ScriptText
			int child = r.ReadCompactIndex();
			r.ReadCompactIndex(); // FriendlyName

			var formals = new List<UeParameter>();
			var seen = new HashSet<int>();
			while ( child > 0 && seen.Add( child ) )
			{
				var prop = pkg.ResolveRef( child ).LocalExport;
				if ( prop == null || prop.PackageIndex != exp.Index + 1 || !prop.ClassName.EndsWith( "Property", StringComparison.Ordinal ) )
					break;
				var pr = pkg.CreateExportReader( prop );
				pkg.ReadObjectHeader( pr, prop );
				pr.ReadCompactIndex(); // Super
				child = pr.ReadCompactIndex(); // Next
				pr.Skip( 4 ); // ArrayDim + ElementSize
				uint flags = pr.ReadUInt32();
				bool isParam = (flags & 0x80u) != 0;
				bool isReturn = (flags & 0x400u) != 0;
				bool isOut = (flags & 0x100u) != 0;
				bool isOptional = (flags & 0x10u) != 0;
				if ( isParam && !isReturn )
					formals.Add( new UeParameter( prop.ObjectName, prop.ClassName, isOut, isOptional ) );
				var tmpl = CreatePropertyTemplate( pkg, prop, out _ );
				if ( tmpl != null ) fn.LocalTemplates[prop.ObjectName] = tmpl;
			}
			fn.Parameters = formals.ToArray();

			r.Skip( 12 ); // StructFlags, Line, TextPos
			int scriptSize = r.ReadInt32();
			if ( scriptSize == 0 && r.Remaining >= 7 )
			{
				fn.NativeIndex = r.ReadUInt16();
				r.ReadByte(); // OperPrecedence
				fn.FunctionFlags = r.ReadUInt32();
				fn.IsNative = (fn.FunctionFlags & 0x400u) != 0 || fn.NativeIndex != 0;
			}
		}
		catch
		{
			// Leave header partial; compilation will report detailed error if invoked.
		}
	}

	UeState ReadStateHeader( UeClass ownerClass, UnrealPackage pkg, UnrealExport exp, ILookup<int, UnrealExport> members )
	{
		var st = new UeState
		{
			OwnerClass = ownerClass,
			Name = exp.ObjectName,
			Package = pkg,
			Export = exp
		};
		foreach ( var member in members[exp.Index + 1] )
		{
			if ( member.ClassName == "Function" )
			{
				var fn = ReadFunctionHeader( ownerClass, pkg, member );
				st.Methods[fn.Name] = fn;
			}
		}
		// State flags (IsAuto) live at the end of the export (last 4 bytes of UState).
		try
		{
			var r = pkg.CreateExportReader( exp );
			if ( r.Length >= 22 )
			{
				r.Position = r.End - 22;
				st.ProbeMask = r.ReadUInt32() | ((ulong)r.ReadUInt32() << 32);
				st.IgnoreMask = r.ReadUInt32() | ((ulong)r.ReadUInt32() << 32);
				r.ReadUInt16(); // LabelTableOffset
				st.IsAuto = (r.ReadUInt32() & 2u) != 0;
			}
		}
		catch { }
		return st;
	}

	Func<UeValue> CreatePropertyTemplate( UnrealPackage pkg, UnrealExport prop, out (string ElementClass, string StructName)? arrayElem, int depth = 0 )
	{
		arrayElem = null;
		if ( depth >= 32 ) return null;
		switch ( prop.ClassName )
		{
			case "IntProperty": return () => UeValue.Zero;
			case "ByteProperty": return () => UeValue.FromByte( 0 );
			case "BoolProperty": return () => UeValue.False;
			case "FloatProperty": return () => UeValue.FromFloat( 0f );
			case "NameProperty": return () => UeValue.FromName( "None" );
			case "StrProperty": return () => UeValue.FromString( "" );
			case "ObjectProperty":
			case "ClassProperty": return () => UeValue.Null;
			case "ArrayProperty":
			{
				Func<UeValue> innerFactory = () => UeValue.Null;
				try
				{
					var r = pkg.CreateExportReader( prop );
					pkg.ReadObjectHeader( r, prop );
					r.ReadCompactIndex(); r.ReadCompactIndex(); // Super, Next
					r.Skip( 8 ); // ArrayDim, ElementSize, PropertyFlags
					r.ReadCompactIndex(); // Category
					if ( r.Remaining >= 1 )
					{
						var innerRef = pkg.ResolveRef( r.ReadCompactIndex() );
						if ( innerRef.LocalExport != null )
						{
							string structName = innerRef.LocalExport.ClassName == "StructProperty"
								? ReadStructPropertyName( pkg, innerRef.LocalExport ) : null;
							arrayElem = (innerRef.LocalExport.ClassName, structName);
							innerFactory = CreatePropertyTemplate( pkg, innerRef.LocalExport, out _, depth + 1 ) ?? (() => UeValue.Null);
						}
					}
				}
				catch { }
				return () => UeValue.FromArray( new UeArray( innerFactory ) );
			}
			case "StructProperty":
			{
				string structName = ReadStructPropertyName( pkg, prop );
				if ( structName.Equals( "Vector", StringComparison.OrdinalIgnoreCase ) )
					return () => UeValue.FromVector( NumVec3.Zero );
				if ( structName.Equals( "Rotator", StringComparison.OrdinalIgnoreCase ) )
					return () => UeValue.FromRotator( UeRotator.Zero );
				return () => UeValue.FromStruct( new UeStruct( structName ) );
			}
			default: return null;
		}
	}

	static string ReadStructPropertyName( UnrealPackage pkg, UnrealExport prop )
	{
		string structName = prop.ObjectName;
		try
		{
			var r = pkg.CreateExportReader( prop );
			pkg.ReadObjectHeader( r, prop );
			r.ReadCompactIndex(); r.ReadCompactIndex();
			r.Skip( 8 );
			r.ReadCompactIndex();
			if ( r.Remaining >= 1 )
			{
				var sref = pkg.ResolveRef( r.ReadCompactIndex() );
				if ( !sref.IsNull ) structName = sref.ObjectName;
			}
		}
		catch { }
		return structName;
	}

	public void ApplyUnrealProperties( Dictionary<string, UeValue> target, Dictionary<string, Func<UeValue>> templates,
		List<UnrealProperty> props, UnrealPackage fallbackPkg,
		Dictionary<string, (string ElementClass, string StructName)> arrayElementTypes = null )
	{
		if ( props == null ) return;
		// Track fixed-array properties (ArrayIndex > 0 or multiple indices).
		var multiIndex = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var p in props )
			if ( p.ArrayIndex > 0 ) multiIndex.Add( p.Name );

		foreach ( var prop in props )
		{
			var srcPkg = prop.SourcePackage ?? fallbackPkg;
			if ( prop.Type == UnrealPropertyType.Array )
			{
				(string ElementClass, string StructName)? elemMeta = null;
				if ( arrayElementTypes != null && arrayElementTypes.TryGetValue( prop.Name, out var found ) )
					elemMeta = found;
				var arr = ReadDynamicArrayProperty( prop, srcPkg, elemMeta );
				if ( arr != null ) target[prop.Name] = UeValue.FromArray( arr );
				continue;
			}

			var val = ConvertProperty( prop, srcPkg );
			bool hasExisting = target.TryGetValue( prop.Name, out var existing );
			if ( multiIndex.Contains( prop.Name ) || (hasExisting && existing.Kind == UeValueKind.Array) )
			{
				if ( !hasExisting || existing.Kind != UeValueKind.Array )
				{
					var arr = new UeArray();
					if ( hasExisting && existing.Kind != UeValueKind.None ) arr.Set( 0, existing );
					existing = UeValue.FromArray( arr );
					target[prop.Name] = existing;
				}
				existing.AsArray.Set( prop.ArrayIndex, val );
			}
			else
			{
				target[prop.Name] = val;
			}
		}
	}

	UeArray ReadDynamicArrayProperty( UnrealProperty prop, UnrealPackage srcPkg, (string ElementClass, string StructName)? elemMeta )
	{
		if ( srcPkg == null || prop.SourceExport == null || prop.RawSize <= 0 ) return new UeArray();
		try
		{
			var source = srcPkg.CreateExportReader( prop.SourceExport );
			var r = new UnrealReader( source.Buffer, prop.RawOffset, prop.RawSize );
			int count = r.ReadCompactIndex();
			if ( count < 0 || count > UeArray.MaxLength ) return new UeArray();

			string elemClass = elemMeta?.ElementClass;
			if ( elemClass == null && (prop.Name.EndsWith( "ItemForSale", StringComparison.OrdinalIgnoreCase )
				|| prop.Name.EndsWith( "Classes", StringComparison.OrdinalIgnoreCase )) )
				elemClass = "ClassProperty";

			Func<UeValue> factory = elemClass switch
			{
				"StrProperty" => () => UeValue.FromString( "" ),
				"IntProperty" => () => UeValue.Zero,
				"FloatProperty" => () => UeValue.FromFloat( 0f ),
				"ByteProperty" => () => UeValue.FromByte( 0 ),
				"BoolProperty" => () => UeValue.False,
				"NameProperty" => () => UeValue.FromName( "None" ),
				"StructProperty" when elemMeta?.StructName?.Equals( "Vector", StringComparison.OrdinalIgnoreCase ) == true => () => UeValue.FromVector( NumVec3.Zero ),
				"StructProperty" when elemMeta?.StructName?.Equals( "Rotator", StringComparison.OrdinalIgnoreCase ) == true => () => UeValue.FromRotator( UeRotator.Zero ),
				"StructProperty" => () => UeValue.FromStruct( new UeStruct( elemMeta?.StructName ?? "" ) ),
				_ => () => UeValue.Null
			};

			var arr = new UeArray( factory );
			if ( elemClass == null || count == 0 ) return arr;

			for ( int i = 0; i < count && r.Remaining > 0; i++ )
			{
				switch ( elemClass )
				{
					case "StrProperty":
						arr.Items.Add( UeValue.FromString( r.ReadFString() ) );
						break;
					case "IntProperty":
						arr.Items.Add( UeValue.FromInt( r.ReadInt32() ) );
						break;
					case "FloatProperty":
						arr.Items.Add( UeValue.FromFloat( r.ReadFloat() ) );
						break;
					case "ByteProperty":
						arr.Items.Add( UeValue.FromByte( r.ReadByte() ) );
						break;
					case "BoolProperty":
						arr.Items.Add( UeValue.FromBool( r.ReadInt32() != 0 ) );
						break;
					case "NameProperty":
						arr.Items.Add( UeValue.FromName( srcPkg.GetName( r.ReadCompactIndex() ) ) );
						break;
					case "ClassProperty":
					case "ObjectProperty":
					{
						var objRef = srcPkg.ResolveRef( r.ReadCompactIndex() );
						if ( objRef.IsNull ) arr.Items.Add( UeValue.Null );
						else if ( elemClass == "ClassProperty" || objRef.ClassName == "Class" )
						{
							var cls = EnsureSyntheticClass( objRef.PackageName, objRef.ObjectName, null );
							arr.Items.Add( UeValue.FromClass( cls ) );
						}
						else
						{
							arr.Items.Add( UeValue.FromString( $"{objRef.PackageName}.{objRef.ObjectPath}" ) );
						}
						break;
					}
					case "StructProperty":
					{
						string sName = elemMeta?.StructName ?? "";
						if ( sName.Equals( "Vector", StringComparison.OrdinalIgnoreCase ) )
							arr.Items.Add( UeValue.FromVector( new NumVec3( r.ReadFloat(), r.ReadFloat(), r.ReadFloat() ) ) );
						else if ( sName.Equals( "Rotator", StringComparison.OrdinalIgnoreCase ) )
							arr.Items.Add( UeValue.FromRotator( new UeRotator( r.ReadInt32(), r.ReadInt32(), r.ReadInt32() ) ) );
						else
						{
							var subProps = UnrealProperties.ReadProperties( r, srcPkg, r.End );
							var st = new UeStruct( sName );
							foreach ( var sp in subProps )
								st.Set( sp.Name, ConvertProperty( sp, sp.SourcePackage ?? srcPkg ) );
							arr.Items.Add( UeValue.FromStruct( st ) );
						}
						break;
					}
					default:
						return arr;
				}
			}
			return arr;
		}
		catch
		{
			return new UeArray();
		}
	}

	/// <summary>
	/// Parses a UE2 .ini file into section overrides ([Package.ClassName]) applied to loaded classes.
	/// Supports Key=Value, Key[i]=Value, +Key=Value (array append), -Key=Value (array remove), and (Field=Val,...) structs.
	/// </summary>
	public void LoadIniText( string iniText )
	{
		if ( string.IsNullOrEmpty( iniText ) ) return;
		string currentSection = null;
		foreach ( var rawLine in iniText.Split( ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries ) )
		{
			string line = rawLine.Trim();
			if ( line.Length == 0 || line[0] is ';' or '#' || line.StartsWith( "//", StringComparison.Ordinal ) )
				continue;
			if ( line[0] == '[' && line[^1] == ']' )
			{
				currentSection = line[1..^1].Trim();
				continue;
			}
			if ( currentSection == null ) continue;
			int eq = line.IndexOf( '=' );
			if ( eq <= 0 ) continue;
			string lhs = line[..eq].Trim();
			string rhs = line[(eq + 1)..].Trim();
			char prefix = '\0';
			if ( lhs[0] is '+' or '-' or '!' )
			{
				prefix = lhs[0];
				lhs = lhs[1..].Trim();
			}
			int? arrIdx = null;
			int lb = lhs.IndexOf( '[' );
			if ( lb > 0 && lhs.EndsWith( ']' ) && int.TryParse( lhs[(lb + 1)..^1], out int parsedIdx ) )
			{
				arrIdx = parsedIdx;
				lhs = lhs[..lb].Trim();
			}
			if ( lhs.Length == 0 ) continue;
			if ( !_iniSections.TryGetValue( currentSection, out var entries ) )
				_iniSections[currentSection] = entries = new();
			entries.Add( (prefix, lhs, arrIdx, rhs) );
		}
	}

	/// <summary>Applies any loaded INI config entries matching <paramref name="cls"/> onto its defaults.</summary>
	public void ApplyConfigOverrides( UeClass cls )
	{
		if ( cls == null || !_iniSections.TryGetValue( cls.QualifiedName, out var entries ) ) return;
		var clearedArrays = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (prefix, key, idx, raw) in entries )
		{
			if ( prefix == '!' )
			{
				if ( cls.Defaults.TryGetValue( key, out var existing ) && existing.AsArray is { } a )
					a.Items.Clear();
				continue;
			}

			bool isArrayProp = cls.ArrayElementTypes.ContainsKey( key )
				|| (cls.Defaults.TryGetValue( key, out var cur ) && cur.Kind == UeValueKind.Array)
				|| prefix is '+' or '-'
				|| idx.HasValue;

			if ( isArrayProp )
			{
				if ( !cls.Defaults.TryGetValue( key, out var arrVal ) || arrVal.AsArray == null )
				{
					var created = cls.PropertyTemplates.TryGetValue( key, out var tmpl ) ? tmpl() : UeValue.FromArray( new UeArray() );
					arrVal = created.AsArray != null ? created : UeValue.FromArray( new UeArray() );
					cls.Defaults[key] = arrVal;
				}
				var arr = arrVal.AsArray;
				var hint = arr.ElementFactory();
				var parsed = ParseConfigValue( raw, hint );
				if ( idx.HasValue )
				{
					arr.Set( idx.Value, parsed );
				}
				else if ( prefix == '-' )
				{
					arr.Items.RemoveAll( item => item.EqualsUe( parsed ) );
				}
				else if ( prefix == '+' )
				{
					arr.Items.Add( parsed );
				}
				else
				{
					if ( clearedArrays.Add( key ) ) arr.Items.Clear();
					arr.Items.Add( parsed );
				}
			}
			else
			{
				var hint = cls.Defaults.TryGetValue( key, out var existing )
					? existing
					: (cls.PropertyTemplates.TryGetValue( key, out var tmpl ) ? tmpl() : UeValue.Null);
				cls.Defaults[key] = ParseConfigValue( raw, hint );
			}
		}
	}

	/// <summary>Parses a UE2 config/property text literal into a <see cref="UeValue"/> using an optional type hint.</summary>
	public static UeValue ParseConfigValue( string raw, UeValue hint ) => ParseConfigValue( raw, hint, 0 );

	static UeValue ParseConfigValue( string raw, UeValue hint, int depth )
	{
		if ( depth >= 32 ) throw new UeScriptException( "Config nesting exceeds 32 levels" );
		raw = raw?.Trim() ?? "";
		if ( raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' )
			return UeValue.FromString( raw[1..^1] );

		if ( raw.Length >= 2 && raw[0] == '(' && raw[^1] == ')' )
		{
			var st = new UeStruct( hint.AsStruct?.StructName ?? "" );
			string inner = raw[1..^1];
			int start = 0;
			bool quoted = false;
			int parens = 0;
			for ( int i = 0; i <= inner.Length; i++ )
			{
				if ( i < inner.Length )
				{
					if ( inner[i] == '"' ) quoted = !quoted;
					else if ( !quoted && inner[i] == '(' ) parens++;
					else if ( !quoted && inner[i] == ')' ) parens--;
				}
				if ( i == inner.Length || (!quoted && parens == 0 && inner[i] == ',') )
				{
					string part = inner[start..i].Trim();
					start = i + 1;
					int eq = part.IndexOf( '=' );
					if ( eq > 0 )
					{
						string fKey = part[..eq].Trim();
						string fVal = part[(eq + 1)..].Trim();
						st.Set( fKey, ParseConfigValue( fVal, UeValue.Null, depth + 1 ) );
					}
				}
			}
			if ( hint.Kind == UeValueKind.Vector )
				return UeValue.FromVector( new NumVec3( st.Get( "X" ).AsFloat(), st.Get( "Y" ).AsFloat(), st.Get( "Z" ).AsFloat() ) );
			if ( hint.Kind == UeValueKind.Rotator )
				return UeValue.FromRotator( new UeRotator( st.Get( "Pitch" ).AsInt(), st.Get( "Yaw" ).AsInt(), st.Get( "Roll" ).AsInt() ) );
			return UeValue.FromStruct( st );
		}

		switch ( hint.Kind )
		{
			case UeValueKind.Bool:
				return UeValue.FromBool( raw.Equals( "True", StringComparison.OrdinalIgnoreCase ) || raw == "1" );
			case UeValueKind.Byte:
				return UeValue.FromByte( byte.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b ) ? b : (byte)0 );
			case UeValueKind.Int:
				return UeValue.FromInt( int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv ) ? iv : 0 );
			case UeValueKind.Float:
				return UeValue.FromFloat( float.TryParse( raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv ) ? fv : 0f );
			case UeValueKind.Name:
				return UeValue.FromName( raw.Trim( '\'' ) );
			case UeValueKind.String:
				return UeValue.FromString( raw );
		}

		if ( raw.Equals( "True", StringComparison.OrdinalIgnoreCase ) ) return UeValue.True;
		if ( raw.Equals( "False", StringComparison.OrdinalIgnoreCase ) ) return UeValue.False;
		if ( int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n ) ) return UeValue.FromInt( n );
		if ( float.TryParse( raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float f ) && float.IsFinite( f ) ) return UeValue.FromFloat( f );
		return UeValue.FromString( raw );
	}

	UeValue ConvertProperty( UnrealProperty prop, UnrealPackage srcPkg )
	{
		switch ( prop.Type )
		{
			case UnrealPropertyType.Bool: return UeValue.FromBool( prop.BoolValue );
			case UnrealPropertyType.Byte: return UeValue.FromByte( (byte)(prop.IntValue & 0xFF) );
			case UnrealPropertyType.Int: return UeValue.FromInt( prop.IntValue );
			case UnrealPropertyType.Float: return UeValue.FromFloat( prop.FloatValue );
			case UnrealPropertyType.Name: return UeValue.FromName( prop.StringValue );
			case UnrealPropertyType.String:
			case UnrealPropertyType.Str: return UeValue.FromString( prop.StringValue );
			case UnrealPropertyType.Vector: return UeValue.FromVector( new NumVec3( prop.Vec3Value.X, prop.Vec3Value.Y, prop.Vec3Value.Z ) );
			case UnrealPropertyType.Rotator: return UeValue.FromRotator( new UeRotator( prop.RotatorValue.Pitch, prop.RotatorValue.Yaw, prop.RotatorValue.Roll ) );
			case UnrealPropertyType.Struct:
			{
				if ( prop.StructName?.Equals( "Vector", StringComparison.OrdinalIgnoreCase ) == true )
					return UeValue.FromVector( new NumVec3( prop.Vec3Value.X, prop.Vec3Value.Y, prop.Vec3Value.Z ) );
				if ( prop.StructName?.Equals( "Rotator", StringComparison.OrdinalIgnoreCase ) == true )
					return UeValue.FromRotator( new UeRotator( prop.RotatorValue.Pitch, prop.RotatorValue.Yaw, prop.RotatorValue.Roll ) );
				var st = new UeStruct( prop.StructName );
				if ( prop.StructProperties != null )
				{
					foreach ( var sub in prop.StructProperties )
						st.Set( sub.Name, ConvertProperty( sub, sub.SourcePackage ?? srcPkg ) );
				}
				return UeValue.FromStruct( st );
			}
			case UnrealPropertyType.Class:
			case UnrealPropertyType.Object:
			{
				if ( srcPkg == null || prop.IntValue == 0 ) return UeValue.Null;
				var objRef = srcPkg.ResolveRef( prop.IntValue );
				if ( objRef.IsNull ) return UeValue.Null;
				if ( prop.Type == UnrealPropertyType.Class || objRef.ClassName == "Class" )
				{
					var cls = EnsureSyntheticClass( objRef.PackageName, objRef.ObjectName, null );
					return UeValue.FromClass( cls );
				}
				// Object reference (e.g. Sound, Mesh, or Actor ref) stored as qualified name/string fallback unless bound in VM.
				return UeValue.FromString( $"{objRef.PackageName}.{objRef.ObjectPath}" );
			}
			default: return UeValue.Null;
		}
	}
}
