// Standalone & s&box-compatible unit tests for UnrealEngine2 math, package/property/BSP parsers, and review fixes.
// Run via sbox-cli --call run_csharp '{"path":"<absolute path to Ue2ParserUnitTests.cs>"}'
// or from any .NET 10 harness referencing unrealengine2.dll + Sandbox managed assemblies.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnrealEngine2;
using UnrealEngine2.Unreal;

void Check( bool passed, string subject )
{
	if ( !passed ) throw new InvalidOperationException( $"FAIL: {subject}" );
}

void CheckApprox( float actual, float expected, float eps, string subject )
{
	if ( MathF.Abs( actual - expected ) > eps )
		throw new InvalidOperationException( $"FAIL: {subject} (expected {expected:F4}, got {actual:F4})" );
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
		var c = UnrealMath.FromUnrealHsv( h, s, v );
		CheckApprox( c.r, er, 1e-4f, $"HSV({h},{s},{v}).R" );
		CheckApprox( c.g, eg, 1e-4f, $"HSV({h},{s},{v}).G" );
		CheckApprox( c.b, eb, 1e-4f, $"HSV({h},{s},{v}).B" );
		CheckApprox( c.a, 1f, 1e-4f, $"HSV({h},{s},{v}).A" );
	}
}

// --- Helper: minimal synthetic UE2 binary package builder ---
static void WriteCompactIndex( BinaryWriter w, int value )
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

static void WriteFString( BinaryWriter w, string s )
{
	if ( string.IsNullOrEmpty( s ) ) { WriteCompactIndex( w, 0 ); return; }
	var bytes = Encoding.Latin1.GetBytes( s + '\0' );
	WriteCompactIndex( w, bytes.Length );
	w.Write( bytes );
}

static byte[] BuildSyntheticPackage(
	string[] names,
	(string ClassPkg, string ClassName, int PkgIdx, string ObjName)[] imports,
	(int ClassIdx, int SuperIdx, int PkgIdx, string ObjName, uint Flags, byte[] Payload)[] exports )
{
	var nameList = new List<string>( names );
	int NameIdx( string s )
	{
		int i = nameList.FindIndex( n => n.Equals( s, StringComparison.OrdinalIgnoreCase ) );
		if ( i >= 0 ) return i;
		nameList.Add( s );
		return nameList.Count - 1;
	}

	foreach ( var imp in imports ) { NameIdx( imp.ClassPkg ); NameIdx( imp.ClassName ); NameIdx( imp.ObjName ); }
	foreach ( var exp in exports ) NameIdx( exp.ObjName );

	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms, Encoding.Latin1 );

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
	w.Write( UnrealPackage.StandardSignature );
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

static byte[] EncodeProperties( Action<BinaryWriter> writeProps, int noneNameIdx )
{
	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms, Encoding.Latin1 );
	writeProps( w );
	WriteCompactIndex( w, noneNameIdx );
	return ms.ToArray();
}

static void WritePropTag( BinaryWriter w, int nameIdx, byte type, byte sizeCode, int? structNameIdx = null, bool boolVal = false )
{
	WriteCompactIndex( w, nameIdx );
	byte info = (byte)(type | (sizeCode << 4));
	if ( type == 3 && boolVal ) info |= 0x80;
	w.Write( info );
	if ( type == 10 && structNameIdx.HasValue )
		WriteCompactIndex( w, structNameIdx.Value );
}

// --- 2. UnrealPackage export indexing (unique direct storage + collision promotion) & UnrealProperties ---
{
	// Names: 0=None, 1=GroupA, 2=GroupB, 3=Shared, 4=UniqueTex, 5=Title, 6=Vector, 7=Location, 8=bEnabled, 9=DrawScale, 10=LightHue
	var names = new[] { "None", "GroupA", "GroupB", "Shared", "UniqueTex", "Title", "Vector", "Location", "bEnabled", "DrawScale", "LightHue", "FallbackMaterial", "PanRate" };
	var imports = new[]
	{
		("Core", "Class", 0, "Package"),         // -1
		("Core", "Class", 0, "Texture"),         // -2
		("Core", "Class", 0, "Shader"),          // -3
		("Core", "Class", 0, "LevelSummary"),    // -4
		("Core", "Class", 0, "PlayerStart"),     // -5
		("Core", "Class", 0, "Light"),           // -6
		("Core", "Class", 0, "ScriptedTexture"), // -7
		("Core", "Class", 0, "VariableTexPanner")// -8
	};

	byte[] summaryPayload = EncodeProperties( w =>
	{
		// Title = "Synthetic Lab" (StrProperty type=13, sizeCode=5 => 1-byte length prefix)
		byte[] strBytes;
		using ( var sm = new MemoryStream() )
		using ( var sw = new BinaryWriter( sm, Encoding.Latin1 ) )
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
		// Location = (100, -200, 300) (StructProperty type=10, Vector=6, sizeCode=3 => 12 bytes)
		WritePropTag( w, 7, 10, 3, structNameIdx: 6 );
		w.Write( 100f ); w.Write( -200f ); w.Write( 300f );
		// bEnabled = true (BoolProperty type=3, sizeCode=0)
		WritePropTag( w, 8, 3, 0, boolVal: true );
		// DrawScale = 2.5f (FloatProperty type=4, sizeCode=2 => 4 bytes)
		WritePropTag( w, 9, 4, 2 );
		w.Write( 2.5f );
	}, 0 );

	// Deliberately corrupt Light actor: RF_HasStack flag with truncated 2-byte payload (throws EndOfStreamException in ReadObjectHeader)
	byte[] corruptLightPayload = new byte[] { 1, 2 };

	// ScriptedTexture with FallbackMaterial -> export 4 (UniqueTex, 1-based ref = 4)
	byte[] scriptedTexPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 11, 5, 5 ); // ObjectProperty type=5, 1-byte size
		w.Write( (byte)1 );
		WriteCompactIndex( w, 4 ); // ref to export index 3 (UniqueTex)
	}, 0 );

	// VariableTexPanner with PanRate = 0.75f
	byte[] varPannerPayload = EncodeProperties( w =>
	{
		WritePropTag( w, 12, 4, 2 ); // FloatProperty
		w.Write( 0.75f );
	}, 0 );

	var exports = new (int, int, int, string, uint, byte[])[]
	{
		(-1, 0, 0, "GroupA", 0u, Array.Empty<byte>()),          // 1
		(-1, 0, 0, "GroupB", 0u, Array.Empty<byte>()),          // 2
		(-2, 0, 1, "Shared", 0u, new byte[] { 0 }),             // 3: GroupA.Shared (Texture)
		(-2, 0, 0, "UniqueTex", 0u, new byte[] { 0 }),          // 4: UniqueTex (Texture)
		(-3, 0, 2, "Shared", 0u, new byte[] { 0 }),             // 5: GroupB.Shared (Shader)
		(-4, 0, 0, "LevelSummary", 0u, summaryPayload),         // 6: LevelSummary
		(-5, 0, 0, "PlayerStart0", 0u, startPayload),           // 7: PlayerStart0
		(-6, 0, 0, "CorruptLight0", UnrealPackage.RF_HasStack, corruptLightPayload), // 8: CorruptLight0 (truncated stack!)
		(-7, 0, 0, "ScreenST", 0u, scriptedTexPayload),         // 9: ScreenST (ScriptedTexture)
		(-8, 0, 0, "FallPan", 0u, varPannerPayload),            // 10: FallPan (VariableTexPanner)
	};

	byte[] pkgBytes = BuildSyntheticPackage( names, imports, exports );
	var pkg = UnrealPackage.Read( "SyntheticMap", pkgBytes, "Maps/SyntheticMap.rom" );

	// Export indexing checks (Finding 9)
	Check( pkg.FindExport( "UniqueTex", "Texture" )?.Index == 3, "Unique export lookup" );
	Check( pkg.FindExport( "GroupA.Shared" )?.Index == 2, "Exact full path lookup (GroupA.Shared)" );
	Check( pkg.FindExport( "GroupB.Shared" )?.Index == 4, "Exact full path lookup (GroupB.Shared)" );
	Check( pkg.FindExport( "Shared" ) == null, "Ambiguous short name returns null without class filter" );
	Check( pkg.FindExport( "Shared", "Texture" )?.Index == 2, "Short name disambiguated by expectedClass (Texture)" );
	Check( pkg.FindExport( "Shared", "Shader" )?.Index == 4, "Short name disambiguated by expectedClass (Shader)" );

	// Tagged property checks (Finding 16)
	var psExp = pkg.FindExport( "PlayerStart0" );
	var psReader = pkg.CreateExportReader( psExp );
	var psProps = pkg.ReadObjectHeader( psReader, psExp );
	Check( psProps.GetVec3( "Location" ) == new UVec3( 100f, -200f, 300f ), "Vector property read" );
	Check( psProps.GetBool( "bEnabled" ), "Bool property read" );
	CheckApprox( psProps.GetFloat( "DrawScale" ), 2.5f, 1e-4f, "Float property read" );

	// Map title check (Finding 18)
	Check( UnrealLevel.ReadMapTitle( pkg ) == "Synthetic Lab", "ReadMapTitle reads LevelSummary.Title" );

	// Per-actor error isolation check (Finding 2): corrupt light must not abort the map!
	var level = UnrealLevel.Read( pkg, UnrealActorTable.CreateStock() );
	Check( level.PlayerStarts.Count == 1 && level.PlayerStarts[0].Name == "PlayerStart0", "Corrupt actor skipped without aborting level" );
	Check( level.Lights.Count == 0, "Corrupt light actor dropped safely" );

	// Procedural subclasses checks (Finding 6)
	Check( UnrealEngine2Mount.IsTextureClass( "ScriptedTexture" ) && UnrealEngine2Mount.IsTextureClass( "FireTexture" )
		&& UnrealEngine2Mount.IsTextureClass( "WetTexture" ) && UnrealEngine2Mount.IsTextureClass( "WaveTexture" ),
		"IsTextureClass accepts procedural texture subclasses" );
	Check( UnrealEngine2Mount.IsMaterialClass( "VariableTexPanner" ), "IsMaterialClass accepts VariableTexPanner" );
	Check( UnrealEngine2Mount.IsSoundExportClass( "ProceduralSound" ), "IsSoundExportClass accepts ProceduralSound" );

	var stExp = pkg.FindExport( "ScreenST" );
	var stRef = UnrealTexture.ReadProceduralSourceRef( pkg, stExp );
	Check( !stRef.IsNull && stRef.ObjectName == "UniqueTex", "ScriptedTexture FallbackMaterial resolved" );

	var panExp = pkg.FindExport( "FallPan" );
	var panInfo = UnrealTexture.ReadMaterial( pkg, panExp );
	Check( panInfo.UvTransform is UnrealUvPan pan && MathF.Abs( pan.RateU - 0.75f ) < 1e-4f, "VariableTexPanner parsed as UV pan" );
}

// --- 3. Per-format mip plausibility checks (Finding 15) ---
{
	Check( !UnrealTexture.IsPlausibleMip( UnrealTextureFormat.RGBA8, 64, 64, 512 ), "RGBA8 rejects 32x amplification" );
	Check( UnrealTexture.IsPlausibleMip( UnrealTextureFormat.RGBA8, 64, 64, 64 * 64 * 4 ), "RGBA8 accepts exact size" );
	Check( !UnrealTexture.IsPlausibleMip( UnrealTextureFormat.DXT1, 64, 64, 2047 ), "DXT1 rejects short mip" );
	Check( UnrealTexture.IsPlausibleMip( UnrealTextureFormat.DXT1, 64, 64, 2048 ), "DXT1 accepts exact size" );
	Check( UnrealTexture.IsPlausibleMip( UnrealTextureFormat.DXT5, 4, 4, 16 ), "DXT5 accepts single 4x4 block" );
	Check( !UnrealTexture.IsPlausibleMip( UnrealTextureFormat.P8, 16385, 16, 16385 * 16 ), "Rejects width > 16384" );
}

// --- 4. Zone fog BSP pruning + deep BSP stack safety (Findings 11 & 13) ---
{
	var pruneMethod = typeof(MapLoader).GetMethod( "PruneFogBspNodes", BindingFlags.Static | BindingFlags.NonPublic );
	Check( pruneMethod != null, "PruneFogBspNodes method exists" );

	// Synthetic tree: root splits X=0; Back subtree (nodes 1,2,3) all resolve to zone 5; Front subtree splits Y=0 between zone 7 and zone 9
	var nodes = new[]
	{
		new BspNode( new UPlane( 1, 0, 0, 0 ), 0, 0, 0, 0, 0, 0, Back: 1, Front: 4, -1, 0, -1 ),
		new BspNode( new UPlane( 0, 1, 0, 10 ), 0, 0, 0, 0, 5, 5, Back: 2, Front: 3, -1, 0, -1 ),
		new BspNode( new UPlane( 0, 0, 1, 0 ), 0, 0, 0, 0, 5, 5, Back: -1, Front: -1, -1, 0, -1 ),
		new BspNode( new UPlane( 0, 0, 1, 5 ), 0, 0, 0, 0, 5, 5, Back: -1, Front: -1, -1, 0, -1 ),
		new BspNode( new UPlane( 0, 1, 0, 0 ), 0, 0, 0, 0, 7, 9, Back: -1, Front: -1, -1, 0, -1 ),
	};

	var pruned = (List<UeFogBspNode>)pruneMethod.Invoke( null, new object[] { nodes } );
	Check( pruned.Count == 2, $"Uniform back subtree collapsed from 5 to 2 nodes (got {pruned.Count})" );

	int EvalRaw( Vector3 pos )
	{
		int i = 0;
		for ( int s = 0; s < nodes.Length && i >= 0 && i < nodes.Length; s++ )
		{
			var n = nodes[i];
			bool front = n.Plane.X * pos.x + (-n.Plane.Y) * pos.y + n.Plane.Z * pos.z >= n.Plane.W * UnrealMath.UnitScale;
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

	var rng = new Random( 42 );
	for ( int k = 0; k < 500; k++ )
	{
		var pt = new Vector3( (float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100) );
		Check( EvalRaw( pt ) == EvalPruned( pt ), $"Pruned ZoneAt matches raw at {pt}" );
	}

	// Deep 20,000-node linear chain must not stack overflow
	const int deepCount = 20_000;
	var deepNodes = new BspNode[deepCount];
	for ( int i = 0; i < deepCount; i++ )
		deepNodes[i] = new BspNode( new UPlane( 1, 0, 0, i ), 0, 0, 0, 0, 3, 3, Back: i + 1 < deepCount ? i + 1 : -1, Front: -1, -1, 0, -1 );
	var prunedDeep = (List<UeFogBspNode>)pruneMethod.Invoke( null, new object[] { deepNodes } );
	Check( prunedDeep.Count == 1 && prunedDeep[0].BackZone == 3 && prunedDeep[0].FrontZone == 3, "20,000-node linear BSP chain pruned iteratively without stack overflow" );
}

// --- 5. Finding 5 (no Scramble Mode linked animations) & Finding 7 (DrawStyle 0 blend mode) ---
{
	var linkedField = typeof(KillingFloorMount).GetField( "LinkedAnimations", BindingFlags.Static | BindingFlags.NonPublic );
	var linked = (Dictionary<string, string>)linkedField.GetValue( null );
	Check( !linked.ContainsKey( "KF_Freaks_Trip.CLOT_Freak" ) && !linked.ContainsKey( "KF_Freaks_Trip.Stalker_Freak" ),
		"Scramble Mode Zombie*Mix animations excluded from stock specimen meshes" );
	Check( linked.ContainsKey( "KFMapObjects.Drapes" ) && linked.ContainsKey( "KFMapObjects.Trader_Cam" ),
		"Stock KFMod decorative LinkSkelAnim entries preserved" );

	var mapDrawStyle = typeof(UeEmitter).GetMethod( "MapDrawStyleToBlendMode", BindingFlags.Static | BindingFlags.NonPublic );
	Check( (int)mapDrawStyle.Invoke( null, new object[] { 0 } ) == 0, "Particle DrawStyle 0 (PTDS_Regular) maps to blend mode 0 (opaque/alpha)" );
	Check( (int)mapDrawStyle.Invoke( null, new object[] { 3 } ) == 1, "Particle DrawStyle 3 (PTDS_Translucent) maps to blend mode 1 (additive)" );
}

return "PASS: All UnrealEngine2 parser, math, and review-fix unit tests passed.";
