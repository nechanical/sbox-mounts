// Standalone & s&box-compatible unit tests for UnrealEngine2 math, package/property/BSP parsers, and review fixes.
// Run via sbox-cli --call run_csharp '{"path":"<absolute path to Ue2ParserUnitTests.cs>"}'
// For an offline run against the local engine, use Tests/RunUnitTests.ps1.

void Check( bool passed, string subject )
{
	if ( !passed ) throw new System.InvalidOperationException( $"FAIL: {subject}" );
}

void CheckApprox( float actual, float expected, float eps, string subject )
{
	if ( System.MathF.Abs( actual - expected ) > eps )
		throw new System.InvalidOperationException( $"FAIL: {subject} (expected {expected:F4}, got {actual:F4})" );
}

// --- 1. UnrealMath.FromUnrealHsv (UE FGetHSV three-segment 85-step linear ramp) ---
{
	var cases = new (byte H, byte S, byte V, float R, float G, float B)[]
	{
		(0,   0,   255, 1f,          0f,          0f),
		(21,  0,   255, 64f / 85f,   21f / 85f,   0f),
		(42,  0,   255, 43f / 85f,   42f / 85f,   0f),
		(85,  0,   255, 0f,          1f,          0f),
		(128, 0,   255, 0f,          42f / 85f,   43f / 85f),
		(170, 0,   255, 0f,          0f,          1f),
		(213, 0,   255, 43f / 85f,   0f,          42f / 85f),
		(255, 0,   255, 1f,          0f,          0f),
		(30,  127, 255, (55f / 85f) + (1f - 55f / 85f) * (127f / 255f),
		                (30f / 85f) + (1f - 30f / 85f) * (127f / 255f),
		                127f / 255f),
		(42,  255, 255, 1f,          1f,          1f),
		(42,  255, 0,   0f,          0f,          0f),
		(85,  0,   128, 0f,          128f / 255f, 0f),
	};

	foreach ( var (h, s, v, er, eg, eb) in cases )
	{
		var c = UnrealEngine2.UnrealMath.FromUnrealHsv( h, s, v );
		CheckApprox( c.r, er, 1e-4f, $"HSV({h},{s},{v}).R" );
		CheckApprox( c.g, eg, 1e-4f, $"HSV({h},{s},{v}).G" );
		CheckApprox( c.b, eb, 1e-4f, $"HSV({h},{s},{v}).B" );
		CheckApprox( c.a, 1f, 1e-4f, $"HSV({h},{s},{v}).A" );
	}
}

// --- Helper: minimal synthetic UE2 binary package builder ---
static void WriteCompactIndex( System.IO.BinaryWriter w, int value )
{
	bool neg = value < 0;
	uint v = (uint)(neg ? -value : value);
	byte b0 = (byte)(v & 0x3F);
	if ( neg ) b0 |= 0x80;
	if ( v >= 0x40 ) b0 |= 0x40;
	w.Write( b0 );
	if ( v < 0x40 ) return;
	v >>= 6;
	while ( true )
	{
		byte b = (byte)(v & 0x7F);
		v >>= 7;
		if ( v != 0 ) b |= 0x80;
		w.Write( b );
		if ( v == 0 ) break;
	}
}

static void WriteFString( System.IO.BinaryWriter w, string s )
{
	if ( string.IsNullOrEmpty( s ) ) { WriteCompactIndex( w, 0 ); return; }
	var bytes = System.Text.Encoding.Latin1.GetBytes( s + '\0' );
	WriteCompactIndex( w, bytes.Length );
	w.Write( bytes );
}

static byte[] BuildSyntheticPackage(
	string[] names,
	(string ClassPkg, string ClassName, int PkgIdx, string ObjName)[] imports,
	(int ClassIdx, int SuperIdx, int PkgIdx, string ObjName, uint Flags, byte[] Payload)[] exports )
{
	var nameList = new System.Collections.Generic.List<string>( names );
	int NameIdx( string s )
	{
		int i = nameList.FindIndex( n => n.Equals( s, System.StringComparison.OrdinalIgnoreCase ) );
		if ( i >= 0 ) return i;
		nameList.Add( s );
		return nameList.Count - 1;
	}

	foreach ( var imp in imports ) { NameIdx( imp.ClassPkg ); NameIdx( imp.ClassName ); NameIdx( imp.ObjName ); }
	foreach ( var exp in exports ) NameIdx( exp.ObjName );

	using var ms = new System.IO.MemoryStream();
	using var w = new System.IO.BinaryWriter( ms, System.Text.Encoding.Latin1 );

	// Reserve 64-byte header
	w.Write( new byte[64] );

	// Write payloads
	var offsets = new int[exports.Length];
	for ( int i = 0; i < exports.Length; i++ )
	{
		offsets[i] = (int)ms.Position;
		if ( exports[i].Payload is { Length: > 0 } payload )
			w.Write( payload );
	}

	// Name table
	int nameOffset = (int)ms.Position;
	foreach ( var name in nameList )
	{
		WriteFString( w, name );
		w.Write( 0u );
	}

	// Import table
	int importOffset = (int)ms.Position;
	foreach ( var imp in imports )
	{
		WriteCompactIndex( w, NameIdx( imp.ClassPkg ) );
		WriteCompactIndex( w, NameIdx( imp.ClassName ) );
		w.Write( imp.PkgIdx );
		WriteCompactIndex( w, NameIdx( imp.ObjName ) );
	}

	// Export table
	int exportOffset = (int)ms.Position;
	for ( int i = 0; i < exports.Length; i++ )
	{
		var exp = exports[i];
		WriteCompactIndex( w, exp.ClassIdx );
		WriteCompactIndex( w, exp.SuperIdx );
		w.Write( exp.PkgIdx );
		WriteCompactIndex( w, NameIdx( exp.ObjName ) );
		w.Write( exp.Flags );
		int size = exp.Payload?.Length ?? 0;
		WriteCompactIndex( w, size );
		if ( size > 0 ) WriteCompactIndex( w, offsets[i] );
	}

	// Patch header
	ms.Position = 0;
	w.Write( UnrealEngine2.Unreal.UnrealPackage.StandardSignature );
	w.Write( (ushort)128 );
	w.Write( (ushort)29 );
	w.Write( 0u );
	w.Write( nameList.Count );
	w.Write( nameOffset );
	w.Write( exports.Length );
	w.Write( exportOffset );
	w.Write( imports.Length );
	w.Write( importOffset );
	return ms.ToArray();
}

static byte[] EncodeProperties( System.Action<System.IO.BinaryWriter> writeProps, int noneNameIdx )
{
	using var ms = new System.IO.MemoryStream();
	using var w = new System.IO.BinaryWriter( ms, System.Text.Encoding.Latin1 );
	writeProps( w );
	WriteCompactIndex( w, noneNameIdx );
	return ms.ToArray();
}

static void WritePropTag( System.IO.BinaryWriter w, int nameIdx, byte type, byte sizeCode, int? structNameIdx = null, bool boolVal = false )
{
	WriteCompactIndex( w, nameIdx );
	byte info = (byte)(type | (sizeCode << 4));
	if ( type == 3 && boolVal ) info |= 0x80;
	w.Write( info );
	if ( type == 10 && structNameIdx.HasValue )
		WriteCompactIndex( w, structNameIdx.Value );
}

// --- 2. UnrealPackage export indexing, UnrealProperties, FinalBlend ZTest/AlphaModulate, FadeColor, inherited Spec ---
{
	var names = new[]
	{
		"None", "GroupA", "GroupB", "Shared", "UniqueTex", "Title", "Vector", "Location", "bEnabled", "DrawScale",
		"LightHue", "FallbackMaterial", "PanRate", "FrameBufferBlending", "ZTest", "Material",
		"Color1", "Color2", "FadePeriod", "FadePhase", "ColorFadeType", "Color",
		"vector", "Nested", "InnerStruct", "Tag", "UseTrigger", "CustomUseTrigger"
	};
	var imports = new[]
	{
		("Core", "Class", 0, "Package"),           // -1
		("Core", "Class", 0, "Texture"),           // -2
		("Core", "Class", 0, "Shader"),            // -3
		("Core", "Class", 0, "LevelSummary"),      // -4
		("Core", "Class", 0, "PlayerStart"),       // -5
		("Core", "Class", 0, "Light"),             // -6
		("Core", "Class", 0, "ScriptedTexture"),   // -7
		("Core", "Class", 0, "VariableTexPanner"), // -8
		("Core", "Class", 0, "FinalBlend"),        // -9
		("Core", "Class", 0, "FadeColor"),         // -10
		("Core", "Class", 0, "UseTrigger"),        // -11
		("Core", "Class", 0, "Class"),             // -12
	};

	byte[] summaryPayload = EncodeProperties( w =>
	{
		byte[] strBytes;
		using ( var sm = new System.IO.MemoryStream() )
		using ( var sw = new System.IO.BinaryWriter( sm, System.Text.Encoding.Latin1 ) )
		{
			WriteFString( sw, "Synthetic Lab" );
			strBytes = sm.ToArray();
		}
		WritePropTag( w, 5, 13, 5 );
		w.Write( (byte)strBytes.Length );
		w.Write( strBytes );
	}, 0 );

	byte[] startPayload = EncodeProperties( w =>
	{
		// Location with lowercase "vector" struct name (tests case-insensitive IsAtomicStruct)
		WritePropTag( w, 7, 10, 3, structNameIdx: 22 );
		w.Write( 100f ); w.Write( -200f ); w.Write( 300f );
		WritePropTag( w, 8, 3, 0, boolVal: true );
		WritePropTag( w, 9, 4, 2 );
		w.Write( 2.5f );
		// Zero-size ObjectProperty (must not advance past rawSize)
		WritePropTag( w, 15, 5, 5 );
		w.Write( (byte)0 );
	}, 0 );

	byte[] corruptLightPayload = new byte[] { 1, 2 };

	byte[] scriptedTexPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 11, 5, 5 );
		w.Write( (byte)1 );
		WriteCompactIndex( w, 4 );
	}, 0 );

	byte[] varPannerPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 12, 4, 2 );
		w.Write( 0.75f );
	}, 0 );

	// FinalBlend with FrameBufferBlending = 3 (FB_AlphaModulate), ZTest = false, Material = UniqueTex (ref 4)
	byte[] finalBlendPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 13, 1, 0 ); // ByteProperty (1 byte)
		w.Write( (byte)3 );
		WritePropTag( w, 14, 3, 0, boolVal: false ); // BoolProperty ZTest = false
		WritePropTag( w, 15, 5, 5 ); // ObjectProperty Material
		w.Write( (byte)1 );
		WriteCompactIndex( w, 4 );
	}, 0 );

	// FadeColor with Color1=(255,0,0,255), Color2=(0,0,255,128), FadePeriod=2.0, FadePhase=0.5, ColorFadeType=1 (Sinusoidal)
	byte[] fadeColorPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 16, 10, 2, structNameIdx: 21 ); // Color1 (BGRA)
		w.Write( (byte)0 ); w.Write( (byte)0 ); w.Write( (byte)255 ); w.Write( (byte)255 );
		WritePropTag( w, 17, 10, 2, structNameIdx: 21 ); // Color2 (BGRA)
		w.Write( (byte)255 ); w.Write( (byte)0 ); w.Write( (byte)0 ); w.Write( (byte)128 );
		WritePropTag( w, 18, 4, 2 ); w.Write( 2.0f );
		WritePropTag( w, 19, 4, 2 ); w.Write( 0.5f );
		WritePropTag( w, 20, 1, 0 ); w.Write( (byte)1 );
	}, 0 );

	// Deeply nested struct payload (40 levels > MaxRecursionDepth=32) to verify stack-overflow protection
	byte[] BuildNestedStruct( int depth )
	{
		if ( depth == 0 ) return new byte[] { 0 }; // None
		byte[] inner = BuildNestedStruct( depth - 1 );
		using var ms = new System.IO.MemoryStream();
		using var w = new System.IO.BinaryWriter( ms, System.Text.Encoding.Latin1 );
		WritePropTag( w, 23, 10, 6, structNameIdx: 24 ); // sizeCode=6 -> ushort length
		w.Write( (ushort)inner.Length );
		w.Write( inner );
		WriteCompactIndex( w, 0 );
		return ms.ToArray();
	}
	byte[] deepNestedPayload = BuildNestedStruct( 40 );

	// Custom subclass of UseTrigger (export 14 has ClassIdx=0 (Class), SuperIdx=-11 (UseTrigger); export 15 is instance of export 14)
	byte[] customTriggerPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 7, 10, 3, structNameIdx: 6 );
		w.Write( 10f ); w.Write( 20f ); w.Write( 30f );
	}, 0 );

	var exports = new (int, int, int, string, uint, byte[])[]
	{
		(-1, 0, 0, "GroupA", 0u, System.Array.Empty<byte>()),                              // 1
		(-1, 0, 0, "GroupB", 0u, System.Array.Empty<byte>()),                              // 2
		(-2, 0, 1, "Shared", 0u, new byte[] { 0 }),                                        // 3: GroupA.Shared (Texture)
		(-2, 0, 0, "UniqueTex", 0u, new byte[] { 0 }),                                     // 4: UniqueTex (Texture)
		(-3, 0, 2, "Shared", 0u, new byte[] { 0 }),                                        // 5: GroupB.Shared (Shader)
		(-4, 0, 0, "LevelSummary", 0u, summaryPayload),                                    // 6: LevelSummary
		(-5, 0, 0, "PlayerStart0", 0u, startPayload),                                      // 7: PlayerStart0
		(-6, 0, 0, "CorruptLight0", UnrealEngine2.Unreal.UnrealPackage.RF_HasStack, corruptLightPayload), // 8
		(-7, 0, 0, "ScreenST", 0u, scriptedTexPayload),                                    // 9
		(-8, 0, 0, "FallPan", 0u, varPannerPayload),                                       // 10
		(-9, 0, 0, "AlphaModFB", 0u, finalBlendPayload),                                   // 11
		(-10, 0, 0, "PulseFade", 0u, fadeColorPayload),                                    // 12
		(-5, 0, 0, "DeepNestedActor", 0u, deepNestedPayload),                              // 13
		(0, -11, 0, "CustomUseTrigger", 0u, new byte[] { 0 }),                             // 14: Class CustomUseTrigger extends UseTrigger
		(14, 0, 0, "CustomUseTrigger0", 0u, customTriggerPayload),                         // 15: instance of CustomUseTrigger
	};

	byte[] pkgBytes = BuildSyntheticPackage( names, imports, exports );
	var pkg = UnrealEngine2.Unreal.UnrealPackage.Read( "SyntheticMap", pkgBytes, "Maps/SyntheticMap.rom" );

	// Export indexing checks
	Check( pkg.FindExport( "UniqueTex", "Texture" )?.Index == 3, "Unique export lookup" );
	Check( pkg.FindExport( "GroupA.Shared" )?.Index == 2, "Exact full path lookup (GroupA.Shared)" );
	Check( pkg.FindExport( "GroupB.Shared" )?.Index == 4, "Exact full path lookup (GroupB.Shared)" );
	Check( pkg.FindExport( "Shared" ) == null, "Ambiguous short name returns null without class filter" );
	Check( pkg.FindExport( "Shared", "Texture" )?.Index == 2, "Short name disambiguated by expectedClass (Texture)" );
	Check( pkg.FindExport( "Shared", "Shader" )?.Index == 4, "Short name disambiguated by expectedClass (Shader)" );

	// Tagged property checks (including case-insensitive "vector" & zero-size ObjectProperty)
	var psExp = pkg.FindExport( "PlayerStart0" );
	var psReader = pkg.CreateExportReader( psExp );
	var psProps = pkg.ReadObjectHeader( psReader, psExp );
	Check( UnrealEngine2.Unreal.UnrealProperties.GetVec3( psProps, "Location" ) == new UnrealEngine2.Unreal.UVec3( 100f, -200f, 300f ), "Case-insensitive Vector property read" );
	Check( UnrealEngine2.Unreal.UnrealProperties.GetBool( psProps, "bEnabled" ), "Bool property read" );
	CheckApprox( UnrealEngine2.Unreal.UnrealProperties.GetFloat( psProps, "DrawScale" ), 2.5f, 1e-4f, "Float property read" );

	// Deeply nested property recursion guard
	var deepExp = pkg.FindExport( "DeepNestedActor" );
	bool caughtOverflow = false;
	try
	{
		var dr = pkg.CreateExportReader( deepExp );
		_ = pkg.ReadObjectHeader( dr, deepExp );
	}
	catch ( System.IO.InvalidDataException )
	{
		caughtOverflow = true;
	}
	Check( caughtOverflow, "Deeply nested struct properties throw InvalidDataException instead of StackOverflowException" );

	// Map title & per-actor error isolation + inherited Spec check
	Check( UnrealEngine2.Unreal.UnrealLevel.ReadMapTitle( pkg ) == "Synthetic Lab", "ReadMapTitle reads LevelSummary.Title" );
	var testTable = UnrealEngine2.Unreal.UnrealActorTable.CreateStock()
		.Add( "UseTrigger", UnrealEngine2.Unreal.UnrealActorKind.UseTrigger, "ue2_use_trigger", 60f, 60f );
	var level = UnrealEngine2.Unreal.UnrealLevel.Read( pkg, testTable );
	Check( level.PlayerStarts.Count == 1 && level.PlayerStarts[0].Name == "PlayerStart0", "Corrupt & deep-nested actors skipped without aborting level" );
	Check( level.Lights.Count == 0, "Corrupt light actor dropped safely" );
	var inheritedTrigger = level.PointActors.FirstOrDefault( a => a.Name == "CustomUseTrigger0" );
	Check( inheritedTrigger != null && inheritedTrigger.Spec != null && inheritedTrigger.Spec.ClassName == "UseTrigger"
		&& inheritedTrigger.SceneTag == "ue2_use_trigger",
		"Inherited UseTrigger subclass preserves ancestor Spec and SceneTag" );

	// Procedural subclasses, FinalBlend ZTest/AlphaModulate, FadeColor checks
	Check( UnrealEngine2.UnrealEngine2Mount.IsTextureClass( "ScriptedTexture" ) && UnrealEngine2.UnrealEngine2Mount.IsTextureClass( "FireTexture" )
		&& UnrealEngine2.UnrealEngine2Mount.IsTextureClass( "WetTexture" ) && UnrealEngine2.UnrealEngine2Mount.IsTextureClass( "WaveTexture" ),
		"IsTextureClass accepts procedural texture subclasses" );
	Check( UnrealEngine2.UnrealEngine2Mount.IsMaterialClass( "VariableTexPanner" ), "IsMaterialClass accepts VariableTexPanner" );
	Check( UnrealEngine2.UnrealEngine2Mount.IsSoundExportClass( "ProceduralSound" ), "IsSoundExportClass accepts ProceduralSound" );

	var stRef = UnrealEngine2.Unreal.UnrealTexture.ReadProceduralSourceRef( pkg, pkg.FindExport( "ScreenST" ) );
	Check( !stRef.IsNull && stRef.ObjectName == "UniqueTex", "ScriptedTexture FallbackMaterial resolved" );

	var panInfo = UnrealEngine2.Unreal.UnrealTexture.ReadMaterial( pkg, pkg.FindExport( "FallPan" ) );
	Check( panInfo.UvTransform is UnrealEngine2.Unreal.UnrealUvPan pan && System.MathF.Abs( pan.RateU - 0.75f ) < 1e-4f, "VariableTexPanner parsed as UV pan" );

	var fbInfo = UnrealEngine2.Unreal.UnrealTexture.ReadMaterial( pkg, pkg.FindExport( "AlphaModFB" ) );
	Check( fbInfo.BlendMode == UnrealEngine2.Unreal.UnrealBlendMode.AlphaModulate, "FinalBlend FB_AlphaModulate (3) maps to AlphaModulate" );
	Check( fbInfo.HasExplicitZTest && !fbInfo.ZTest, "FinalBlend ZTest=false preserved" );

	var fadeInfo = UnrealEngine2.Unreal.UnrealTexture.ReadMaterial( pkg, pkg.FindExport( "PulseFade" ) );
	Check( fadeInfo.FadeColor is { } fc && System.MathF.Abs( fc.Period - 2.0f ) < 1e-4f && System.MathF.Abs( fc.Phase - 0.5f ) < 1e-4f
		&& fc.Sinusoidal && fc.Color1.R == 255 && fc.Color2.B == 255 && fc.Color2.A == 128,
		"Animated FadeColor parsed with Color1, Color2, Period, Phase, and Sinusoidal mode" );
}

// --- 3. Per-format mip plausibility checks ---
{
	Check( !UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.RGBA8, 64, 64, 512 ), "RGBA8 rejects 32x amplification" );
	Check( UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.RGBA8, 64, 64, 64 * 64 * 4 ), "RGBA8 accepts exact size" );
	Check( !UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.DXT1, 64, 64, 2047 ), "DXT1 rejects short mip" );
	Check( UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.DXT1, 64, 64, 2048 ), "DXT1 accepts exact size" );
	Check( UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.DXT5, 4, 4, 16 ), "DXT5 accepts single 4x4 block" );
	Check( !UnrealEngine2.Unreal.UnrealTexture.IsPlausibleMip( UnrealEngine2.Unreal.UnrealTextureFormat.P8, 16385, 16, 16385 * 16 ), "Rejects width > 16384" );
}

// --- 4. Animation NumFrames upper-bound check ---
{
	byte[] animPayload;
	using ( var ms = new System.IO.MemoryStream() )
	using ( var w = new System.IO.BinaryWriter( ms, System.Text.Encoding.Latin1 ) )
	{
		WriteCompactIndex( w, 0 ); // None properties
		w.Write( 0 );              // Version
		WriteCompactIndex( w, 0 ); // RefBones count = 0
		WriteCompactIndex( w, 0 ); // Moves count = 0
		WriteCompactIndex( w, 1 ); // AnimSeqs count = 1
		w.Write( 0f );             // Bookmark
		WriteCompactIndex( w, 1 ); // SeqName = "BadSeq"
		WriteCompactIndex( w, 0 ); // Groups count = 0
		w.Write( 0 );              // StartFrame
		w.Write( 100_000 );        // Excessive NumFrames > 8192
		WriteCompactIndex( w, 0 ); // Notifies count = 0
		w.Write( 30f );            // Rate
		animPayload = ms.ToArray();
	}

	var animPkgBytes = BuildSyntheticPackage(
		new[] { "None", "BadSeq" },
		new[] { ("Core", "Class", 0, "MeshAnimation") },
		new[] { (-1, 0, 0, "BadAnim", 0u, animPayload) } );
	var animPkg = UnrealEngine2.Unreal.UnrealPackage.Read( "BadAnimPkg", animPkgBytes, "Animations/BadAnimPkg.ukx" );
	bool rejected = false;
	try
	{
		_ = UnrealEngine2.Unreal.UnrealSkeletalMesh.ReadAnimation( animPkg, animPkg.FindExport( "BadAnim" ) );
	}
	catch ( System.IO.InvalidDataException )
	{
		rejected = true;
	}
	Check( rejected, "ReadAnimation rejects excessive NumFrames > 8192" );
}

// --- 5. Cropped FLightBitmap synthesis with non-byte-aligned MinX and nonzero MinY ---
{
	var synthMethod = typeof(UnrealEngine2.MapLoader).GetMethod( "SynthesizeLightMapAtlas",
		System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
	Check( synthMethod != null, "SynthesizeLightMapAtlas method exists" );

	// 16x16 surface, light bitmap cropped to X=[3..8] (SizeX=6, Stride=1), Y=[5..8] (SizeY=4)
	// Set every bit in the 6x4 cropped mask (bits 0..5 of each row = 0x3F).
	var bm = new UnrealEngine2.Unreal.BspLightBitmap
	{
		LightActorRef = 42,
		Bits = new byte[] { 0x3F, 0x3F, 0x3F, 0x3F },
		SizeX = 6,
		SizeY = 4,
		Stride = 1,
		MinX = 3,
		MinY = 5,
		MaxX = 8,
		MaxY = 8
	};
	var lm = new UnrealEngine2.Unreal.BspLightMap
	{
		SurfIndex = 0,
		TextureIndex = 0,
		OffsetX = 0,
		OffsetY = 0,
		SizeX = 16,
		SizeY = 16,
		Base = new UnrealEngine2.Unreal.UVec3( 0, 0, 0 ),
		AxisX = new UnrealEngine2.Unreal.UVec3( 16, 0, 0 ),
		AxisY = new UnrealEngine2.Unreal.UVec3( 0, 16, 0 ),
		Bitmaps = new[] { bm }
	};
	var bsp = new UnrealEngine2.Unreal.UnrealBspModel
	{
		Vectors = new[] { new UnrealEngine2.Unreal.UVec3( 0, 0, 1 ) },
		Surfs = new[] { new UnrealEngine2.Unreal.BspSurf( default, UnrealEngine2.Unreal.UnrealPolyFlags.None, 0, 0, 0, 0, new UnrealEngine2.Unreal.UPlane( 0, 0, 1, 0 ) ) },
		LightMaps = new[] { lm }
	};
	var light = new UnrealEngine2.Unreal.UnrealLightActor
	{
		Name = "TestLight",
		ExportObjectRef = 42,
		Location = new UnrealEngine2.Unreal.UVec3( 80, 100, 100 ),
		Brightness = 128f,
		Radius = 32f,
		Hue = 0,
		Saturation = 255
	};
	var lightsByRef = new System.Collections.Generic.Dictionary<int, UnrealEngine2.Unreal.UnrealLightActor> { [42] = light };
	var zonesByNum = new System.Collections.Generic.Dictionary<byte, UnrealEngine2.Unreal.UnrealZoneFog>();
	var lmToZone = new System.Collections.Generic.Dictionary<int, byte>();

	var rgba = (byte[])synthMethod.Invoke( null, new object[] { bsp, 0, 16, 16, lightsByRef, zonesByNum, null, lmToZone } );
	int LitPixel( int x, int y ) => rgba[(y * 16 + x) * 4];
	Check( LitPixel( 3, 5 ) > 0 && LitPixel( 8, 8 ) > 0, "Cropped FLightBitmap lights texels inside [MinX..MaxX, MinY..MaxY] with non-byte-aligned MinX" );
	Check( LitPixel( 2, 5 ) == 0 && LitPixel( 9, 5 ) == 0 && LitPixel( 3, 4 ) == 0 && LitPixel( 3, 9 ) == 0,
		"Cropped FLightBitmap leaves texels outside [MinX..MaxX, MinY..MaxY] unlit" );
}

// --- 6. UnrealTerrainLayer.GetWorldToUv fallback math ---
{
	var layer = new UnrealEngine2.Unreal.UnrealTerrainLayer { UScale = 4f, VScale = 2f };
	var scale = new UnrealEngine2.Unreal.UVec3( 64f, 32f, 1f );
	var origin = new UnrealEngine2.Unreal.UVec3( -256f, -128f, 0f );
	var (uPlane, vPlane) = layer.GetWorldToUv( scale, origin );
	// At world = origin, U and V should evaluate to 0: dot(plane.xyz, origin) + plane.w == 0
	float uAtOrigin = uPlane.X * origin.X + uPlane.Y * origin.Y + uPlane.W;
	float vAtOrigin = vPlane.X * origin.X + vPlane.Y * origin.Y + vPlane.W;
	CheckApprox( uAtOrigin, 0f, 1e-4f, "Terrain UV fallback U=0 at gridOrigin" );
	CheckApprox( vAtOrigin, 0f, 1e-4f, "Terrain UV fallback V=0 at gridOrigin" );
	// At world = origin + (64 * 4, 32 * 2, 0), U and V should evaluate to 1.0
	float uStep = uPlane.X * (origin.X + 256f) + uPlane.Y * origin.Y + uPlane.W;
	float vStep = vPlane.X * origin.X + vPlane.Y * (origin.Y + 64f) + vPlane.W;
	CheckApprox( uStep, 1f, 1e-4f, "Terrain UV fallback U=1 after sx*UScale" );
	CheckApprox( vStep, 1f, 1e-4f, "Terrain UV fallback V=1 after sy*VScale" );
}

// --- 7. Zone fog BSP pruning + deep BSP stack safety ---
{
	var pruneMethod = typeof(UnrealEngine2.MapLoader).GetMethod( "PruneFogBspNodes",
		System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
	Check( pruneMethod != null, "PruneFogBspNodes method exists" );

	var nodes = new[]
	{
		new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 1, 0, 0, 0 ), 0, 0, 0, 0, 0, 0, Back: 1, Front: 4, -1, 0, -1 ),
		new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 0, 1, 0, 10 ), 0, 0, 0, 0, 5, 5, Back: 2, Front: 3, -1, 0, -1 ),
		new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 0, 0, 1, 0 ), 0, 0, 0, 0, 5, 5, Back: -1, Front: -1, -1, 0, -1 ),
		new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 0, 0, 1, 5 ), 0, 0, 0, 0, 5, 5, Back: -1, Front: -1, -1, 0, -1 ),
		new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 0, 1, 0, 0 ), 0, 0, 0, 0, 7, 9, Back: -1, Front: -1, -1, 0, -1 ),
	};

	var pruned = (System.Collections.Generic.List<UnrealEngine2.UeFogBspNode>)pruneMethod.Invoke( null, new object[] { nodes } );
	Check( pruned.Count == 2, $"Uniform back subtree collapsed from 5 to 2 nodes (got {pruned.Count})" );

	int EvalRaw( Vector3 pos )
	{
		int i = 0;
		for ( int s = 0; s < nodes.Length && i >= 0 && i < nodes.Length; s++ )
		{
			var n = nodes[i];
			bool front = n.Plane.X * pos.x + (-n.Plane.Y) * pos.y + n.Plane.Z * pos.z >= n.Plane.W * UnrealEngine2.UnrealMath.UnitScale;
			int next = front ? n.Front : n.Back;
			if ( next < 0 ) return front ? n.Zone1 : n.Zone0;
			i = next;
		}
		return 0;
	}

	int EvalPruned( Vector3 pos )
	{
		int i = 0;
		for ( int s = 0; s < pruned.Count && i >= 0 && i < pruned.Count; s++ )
		{
			var n = pruned[i];
			bool front = n.Plane.x * pos.x + n.Plane.y * pos.y + n.Plane.z * pos.z >= n.Plane.w;
			int next = front ? n.Front : n.Back;
			if ( next < 0 ) return front ? n.FrontZone : n.BackZone;
			i = next;
		}
		return 0;
	}

	var rng = new System.Random( 42 );
	for ( int k = 0; k < 500; k++ )
	{
		var pt = new Vector3( (float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100) );
		Check( EvalRaw( pt ) == EvalPruned( pt ), $"Pruned ZoneAt matches raw at {pt}" );
	}

	const int deepCount = 20_000;
	var deepNodes = new UnrealEngine2.Unreal.BspNode[deepCount];
	for ( int i = 0; i < deepCount; i++ )
		deepNodes[i] = new UnrealEngine2.Unreal.BspNode( new UnrealEngine2.Unreal.UPlane( 1, 0, 0, i ), 0, 0, 0, 0, 3, 3, Back: i + 1 < deepCount ? i + 1 : -1, Front: -1, -1, 0, -1 );
	var prunedDeep = (System.Collections.Generic.List<UnrealEngine2.UeFogBspNode>)pruneMethod.Invoke( null, new object[] { deepNodes } );
	Check( prunedDeep.Count == 1 && prunedDeep[0].BackZone == 3 && prunedDeep[0].FrontZone == 3, "20,000-node linear BSP chain pruned iteratively without stack overflow" );
}

// --- 8. LinkedAnimations, DrawStyle mapping, and UeMover KeyCount / rotation interpolation ---
{
	var linkedField = typeof(UnrealEngine2.KillingFloorMount).GetField( "LinkedAnimations",
		System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
	var linked = (System.Collections.Generic.Dictionary<string, string>)linkedField.GetValue( null );
	Check( !linked.ContainsKey( "KF_Freaks_Trip.CLOT_Freak" ) && !linked.ContainsKey( "KF_Freaks_Trip.Stalker_Freak" ),
		"Scramble Mode Zombie*Mix animations excluded from stock specimen meshes" );
	Check( linked.ContainsKey( "KFMapObjects.Drapes" ) && linked.ContainsKey( "KFMapObjects.Trader_Cam" ),
		"Stock KFMod decorative LinkSkelAnim entries preserved" );

	var mapDrawStyle = typeof(UnrealEngine2.UeEmitter).GetMethod( "MapDrawStyleToBlendMode",
		System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
	Check( (int)mapDrawStyle.Invoke( null, new object[] { 0 } ) == 0, "Particle DrawStyle 0 (PTDS_Regular) maps to blend mode 0 (opaque/alpha)" );
	Check( (int)mapDrawStyle.Invoke( null, new object[] { 3 } ) == 1, "Particle DrawStyle 3 (PTDS_Translucent) maps to blend mode 1 (additive)" );

	// Verify KFElevator0-style mover (InitialKey=1, NumKeys=1, 2 KeyPositions) has KeyCount==2 and unwrapped rotation works
	var mover = new UnrealEngine2.UeMover
	{
		InitialKey = 1,
		NumKeys = 1,
		KeyPositions = new System.Collections.Generic.List<Vector3> { Vector3.Zero, new Vector3( 0, 0, 128 ) },
		UseShortestRotation = false
	};
	var keyCountProp = typeof(UnrealEngine2.UeMover).GetProperty( "KeyCount",
		System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );
	Check( (int)keyCountProp.GetValue( mover ) == 2, "UeMover KeyCount expands to cover InitialKey+1 for KFElevator0 (NumKeys=1, InitialKey=1)" );

	var interpMethod = typeof(UnrealEngine2.UeMover).GetMethod( "InterpolateAngles",
		System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );
	var midUnwrapped = (Angles)interpMethod.Invoke( mover, new object[] { new Angles( 0, 0, 0 ), new Angles( 0, 360, 0 ), 0.5f } );
	CheckApprox( midUnwrapped.yaw, 180f, 1e-3f, "UeMover InterpolateAngles honors unwrapped 360-degree spin when UseShortestRotation=false" );
	mover.UseShortestRotation = true;
	var midShortest = (Angles)interpMethod.Invoke( mover, new object[] { new Angles( 0, 0, 0 ), new Angles( 0, 360, 0 ), 0.5f } );
	CheckApprox( midShortest.yaw, 0f, 1e-3f, "UeMover InterpolateAngles uses shortest path when UseShortestRotation=true" );
}

// A zero-duration loop starts a timed leg on startup and after each arrival.
{
	var go = new GameObject( false, "KF1 zero-duration mover regression" );
	try
	{
		var mover = go.AddComponent<UnrealEngine2.UeMover>( false );
		mover.KeyPositions = [Vector3.Zero, new Vector3( 32, 0, 0 )];
		mover.InitialState = "ConstantLoop";
		mover.MoveTime = 0f;
		const System.Reflection.BindingFlags privateInstance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
		var moverType = mover.GetType();
		var arrive = moverType.GetMethod( "Arrive", privateInstance );
		var moving = moverType.GetField( "_moving", privateInstance );
		var duration = moverType.GetField( "_activeMoveDuration", privateInstance );

		mover.RestoreInitialState();
		Check( go.LocalPosition == Vector3.Zero && (bool)moving.GetValue( mover ), "Instant loop startup returns before completing the first leg" );
		CheckApprox( (float)duration.GetValue( mover ), 0.005f, 1e-6f, "ConstantLoop uses the retail minimum duration" );
		arrive.Invoke( mover, null );
		Check( go.LocalPosition.x == 32f && (bool)moving.GetValue( mover ), "First loop arrival schedules the return leg" );
		arrive.Invoke( mover, null );
		Check( go.LocalPosition == Vector3.Zero && (bool)moving.GetValue( mover ), "Return arrival starts the next loop without recursion" );

		mover.InitialState = "TriggerToggle";
		mover.RestoreInitialState();
		mover.MoveToKey( 1 );
		Check( go.LocalPosition.x == 32f && !(bool)moving.GetValue( mover ), "Zero-duration non-loop movers still complete immediately" );
	}
	finally { go.Destroy(); }
}

// A local embedded export must never use a different package's registered URI.
{
	var data = BuildSyntheticPackage( ["None"], [("Core", "Class", 0, "Texture")],
		[(0, 0, 0, "Icons", 0u, []), (-1, 0, 1, "Badge", 0u, [])] );
	var primary = UnrealEngine2.Unreal.UnrealPackage.Read( "Shared", data, "Textures/Shared.utx" );
	var embedded = UnrealEngine2.Unreal.UnrealPackage.Read( "Shared", data, "System/Shared.u" );
	var mount = new UnrealEngine2.KillingFloorMount();
	const System.Reflection.BindingFlags privateInstance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
	var paths = typeof(UnrealEngine2.UnrealEngine2Mount).GetField( "_textureMountPaths", privateInstance ).GetValue( mount );
	var add = paths.GetType().GetMethod( "Add" );
	const string resourcePath = "textures/shared/icons/badge.utx";
	add.Invoke( paths, [primary, primary.Exports[1], resourcePath] );
	add.Invoke( paths, [embedded, embedded.Exports[1], resourcePath] );

	string uri = $"mount://kf1/{resourcePath}.vtex";
	Check( mount.TryGetTextureMountPath( primary.ResolveRef( 2 ), out var registered ) && registered == uri,
		"Registered exact local texture still resolves" );
	Check( !mount.TryGetTextureMountPath( embedded.ResolveRef( 2 ), out var collision ) && collision == null,
		"Same-name embedded local texture cannot resolve to the primary package URI" );
	var import = new UnrealEngine2.Unreal.UnrealObjectRef( "Shared", "Badge", "Badge", "Texture", false, null, null );
	Check( mount.TryGetTextureMountPath( import, out var alias ) && alias == uri, "Unqualified import can still use the unique alias" );
}

// Camera overrides belong to the current fog zone and camera.
{
	var fog = new UnrealEngine2.UeZoneFogController
	{
		Fog = new Fog(),
		Nodes = [new() { Plane = new Vector4( 1, 0, 0, 0 ), Front = -1, Back = -1, FrontZone = 1, BackZone = 2 }],
		Zones = [new() { Index = 1, ClearToFogColor = true, Color = Color.Red }, new() { Index = 2 }]
	};
	var first = new CameraComponent { BackgroundColor = Color.Blue };
	var second = new CameraComponent { BackgroundColor = Color.Green };
	const System.Reflection.BindingFlags privateInstance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
	var applyZone = fog.GetType().GetMethod( "ApplyZoneAt", privateInstance );
	var inside = new Vector3( 1, 0, 0 );
	var outside = new Vector3( -1, 0, 0 );

	applyZone.Invoke( fog, [inside, first] );
	Check( first.BackgroundColor == Color.Red, "Clear-to-fog zone applies its color" );
	applyZone.Invoke( fog, [outside, first] );
	Check( first.BackgroundColor == Color.Blue, "Leaving the clear-to-fog zone restores the camera color" );

	applyZone.Invoke( fog, [inside, first] );
	applyZone.Invoke( fog, [inside, second] );
	Check( first.BackgroundColor == Color.Blue && second.BackgroundColor == Color.Red, "Switching cameras restores the previous camera" );
	fog.GetType().GetMethod( "OnDisabled", privateInstance ).Invoke( fog, null );
	Check( second.BackgroundColor == Color.Green, "Disabling the fog controller restores its camera" );

	applyZone.Invoke( fog, [inside, first] );
	var destroy = fog.GetType().GetMethod( "OnDestroy", privateInstance );
	destroy.Invoke( fog, null );
	Check( first.BackgroundColor == Color.Blue, "Destroying the fog controller restores its camera" );
	applyZone.Invoke( fog, [inside, first] );
	first.BackgroundColor = Color.White;
	destroy.Invoke( fog, null );
	Check( first.BackgroundColor == Color.White, "Destroying the controller preserves a later camera color change" );
}

return "PASS: All UnrealEngine2 parser, math, and review-fix unit tests passed.";
