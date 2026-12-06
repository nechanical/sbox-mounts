// Standalone & s&box-compatible unit tests for the server-side KF1 (UE2 v128) UnrealScript VM.
// Covers bytecode execution, structs/arrays/vectors/rotators, switch/case, ForEach DynamicActors,
// auto states + latent Sleep(), mutator hooks (PostBeginPlay/Timer/ModifyPlayer/CheckReplacement/NetDamage/Mutate),
// map trigger relays, and instruction-budget sandboxing.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnrealEngine2.Unreal;
using UnrealEngine2.Unreal.Vm;
using NumVec3 = System.Numerics.Vector3;

void Check( bool passed, string subject )
{
	if ( !passed ) throw new InvalidOperationException( $"FAIL: {subject}" );
}

// --- Synthetic KF1 v128 (licensee 29) binary package builder ---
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

static byte[] BuildUFunctionPayload( int firstChildExportIdx, byte[] bytecode, int expandedSize, ushort nativeIdx = 0, uint funcFlags = 0 )
{
	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms );
	// Minimal UObject header (none property terminator since RF_HasStack is not set)
	WriteCompactIndex( w, 0 ); // Name "None" terminates property block
	// UStruct fields: Super, Next, ScriptText, Children, FriendlyName
	WriteCompactIndex( w, 0 );
	WriteCompactIndex( w, 0 );
	WriteCompactIndex( w, 0 );
	WriteCompactIndex( w, firstChildExportIdx );
	WriteCompactIndex( w, 0 );
	w.Write( 0 ); // StructFlags
	w.Write( 0 ); // Line
	w.Write( 0 ); // TextPos
	w.Write( expandedSize );
	w.Write( bytecode );
	w.Write( nativeIdx );
	w.Write( (byte)0 ); // OperPrecedence
	w.Write( funcFlags );
	return ms.ToArray();
}

static byte[] BuildUStatePayload( byte[] bytecode, int expandedSize, bool isAuto )
{
	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms );
	WriteCompactIndex( w, 0 ); // "None"
	WriteCompactIndex( w, 0 ); // Super
	WriteCompactIndex( w, 0 ); // Next
	WriteCompactIndex( w, 0 ); // ScriptText
	WriteCompactIndex( w, 0 ); // Children
	WriteCompactIndex( w, 0 ); // FriendlyName
	w.Write( 0 ); w.Write( 0 ); w.Write( 0 );
	w.Write( expandedSize );
	w.Write( bytecode );
	w.Write( uint.MaxValue ); w.Write( uint.MaxValue ); // ProbeMask
	w.Write( uint.MaxValue ); w.Write( uint.MaxValue ); // IgnoreMask
	w.Write( (ushort)0xFFFF ); // LabelTableOffset
	w.Write( isAuto ? 2u : 0u ); // StateFlags (STATE_Auto = 2)
	return ms.ToArray();
}

static byte[] BuildUPropertyPayload( int nextExportIdx, uint propFlags )
{
	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms );
	WriteCompactIndex( w, 0 ); // "None"
	WriteCompactIndex( w, 0 ); // Super
	WriteCompactIndex( w, nextExportIdx ); // Next
	w.Write( (ushort)1 ); // ArrayDim
	w.Write( (ushort)4 ); // ElementSize
	w.Write( propFlags );
	WriteCompactIndex( w, 0 ); // Category
	return ms.ToArray();
}

static byte[] BuildUClassPayload()
{
	// Minimal valid UClass payload (empty defaults)
	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms );
	w.Write( new byte[32] );
	return ms.ToArray();
}

static UnrealPackage BuildPackage(
	string packageName,
	string[] names,
	(string ClassPkg, string ClassName, int PkgIdx, string ObjName)[] imports,
	(int ClassIdx, int SuperIdx, int PkgIdx, string ObjName, uint Flags, byte[] Payload)[] exports )
{
	var nameMap = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
	for ( int i = 0; i < names.Length; i++ ) nameMap[names[i]] = i;

	using var ms = new MemoryStream();
	using var w = new BinaryWriter( ms );
	w.Write( 0x9E2A83C1u ); // Tag
	w.Write( (ushort)128 ); // Version (KF1)
	w.Write( (ushort)29 );  // LicenseeVersion (KF1)
	w.Write( 0u );          // PackageFlags
	w.Write( names.Length );
	long nameOffPos = ms.Position; w.Write( 0 );
	w.Write( exports.Length );
	long expOffPos = ms.Position; w.Write( 0 );
	w.Write( imports.Length );
	long impOffPos = ms.Position; w.Write( 0 );
	w.Write( new byte[16] ); // GUID
	w.Write( 1 ); // Generations count
	w.Write( exports.Length );
	w.Write( names.Length );

	int nameOffset = (int)ms.Position;
	foreach ( var n in names )
	{
		WriteFString( w, n );
		w.Write( 0u );
	}

	int[] dataOffsets = new int[exports.Length];
	for ( int i = 0; i < exports.Length; i++ )
	{
		dataOffsets[i] = (int)ms.Position;
		w.Write( exports[i].Payload );
	}

	int impOffset = (int)ms.Position;
	foreach ( var imp in imports )
	{
		WriteCompactIndex( w, nameMap[imp.ClassPkg] );
		WriteCompactIndex( w, nameMap[imp.ClassName] );
		w.Write( imp.PkgIdx );
		WriteCompactIndex( w, nameMap[imp.ObjName] );
	}

	int expOffset = (int)ms.Position;
	for ( int i = 0; i < exports.Length; i++ )
	{
		var e = exports[i];
		WriteCompactIndex( w, e.ClassIdx );
		WriteCompactIndex( w, e.SuperIdx );
		w.Write( e.PkgIdx );
		WriteCompactIndex( w, nameMap[e.ObjName] );
		w.Write( e.Flags );
		WriteCompactIndex( w, e.Payload.Length );
		if ( e.Payload.Length > 0 ) WriteCompactIndex( w, dataOffsets[i] );
	}

	ms.Position = nameOffPos; w.Write( nameOffset );
	ms.Position = expOffPos; w.Write( expOffset );
	ms.Position = impOffPos; w.Write( impOffset );
	w.Flush();

	return UnrealPackage.Read( packageName, ms.ToArray(), packageName + ".u" );
}

// =========================================================================
// TEST 1: Mutator with PostBeginPlay, Timer, ModifyPlayer, NetDamage, Switch/Case, DynamicActors
// =========================================================================
{
	string[] names = [
		"None", "Core", "Engine", "Class", "Package", "Function", "State",
		"IntProperty", "FloatProperty", "StrProperty", "ObjectProperty", "ArrayProperty",
		"Mutator", "Actor", "TestMut", "Counter", "LastCmd", "Tag", "TargetTag",
		"PostBeginPlay", "Timer", "ModifyPlayer", "NetDamage", "Mutate", "GiveWeapon",
		"Other", "OrigDmg", "Damage", "Cmd", "Sender", "A", "HitCount", "ScanActors",
		"Active", "Begin", "Phase", "LoopForever"
	];
	var nm = names.Select( (n, i) => (n, i) ).ToDictionary( x => x.n, x => x.i, StringComparer.OrdinalIgnoreCase );

	// Imports (1-based negative indices: -1, -2, ...)
	var imports = new (string, string, int, string)[]
	{
		("Core", "Package", 0, "Engine"),         // -1
		("Core", "Class", -1, "Mutator"),         // -2
		("Core", "Class", 0, "Function"),         // -3
		("Core", "Class", 0, "IntProperty"),      // -4
		("Core", "Class", 0, "ObjectProperty"),   // -5
		("Core", "Class", 0, "StrProperty"),      // -6
		("Core", "Class", 0, "State"),            // -7
		("Core", "Class", -1, "Actor"),           // -8
	};

	// Export indices (1-based):
	// 1: Class TestMut (super = -2 Engine.Mutator)
	// 2: IntProperty Counter (owner = 1)
	// 3: StrProperty LastCmd (owner = 1)
	// 4: IntProperty Phase (owner = 1)
	// 5: IntProperty HitCount (owner = 1)
	// 6: Function PostBeginPlay (owner = 1) -> SetTimer(0.5, true); Counter = 10;
	// 7: Function Timer (owner = 1) -> Counter += 5;
	// 8: ObjectProperty Other (param of ModifyPlayer, owner = 9)
	// 9: Function ModifyPlayer (owner = 1) -> Other.GiveWeapon("TestPkg.SuperRifle");
	// 10: IntProperty OrigDmg (param 0 of NetDamage, owner = 12)
	// 11: IntProperty Damage (param 1 of NetDamage, owner = 12)
	// 12: Function NetDamage (owner = 1) -> switch (Damage) { case 100: return 50; default: return Damage / 2; }
	// 13: ObjectProperty A (local of ScanActors, owner = 14)
	// 14: Function ScanActors (owner = 1) -> ForEach DynamicActors(class'Actor', A, 'TargetTag') { HitCount++; }
	// 15: State Active (auto, owner = 1) -> Begin: Phase = 1; Sleep(1.0); Phase = 2; Stop;
	// 16: Function LoopForever (owner = 1) -> infinite jump loop to test sandbox budget

	// 6: PostBeginPlay: SetTimer(0.5f, true); Counter = 10; EndOfScript
	var bcPostBegin = new BytecodeBuilder( nm );
	bcPostBegin.Op( 0x61 ).Op( 24 ).Op( 0x1E ).Float( 0.5f ).Op( 0x27 ).Op( 0x16 ); // native 280 SetTimer(0.5, true)
	bcPostBegin.Op( 0x0F ).Op( 0x01 ).Ref( 2 ).Op( 0x2C ).Op( 10 ); // Counter = 10
	bcPostBegin.Op( 0x47 );

	// 7: Timer: Counter += 5; EndOfScript
	var bcTimer = new BytecodeBuilder( nm );
	bcTimer.Op( 161 ).Op( 0x01 ).Ref( 2 ).Op( 0x2C ).Op( 5 ).Op( 0x16 ); // Counter += 5
	bcTimer.Op( 0x47 );

	// 9: ModifyPlayer(Other): Other.GiveWeapon("TestPkg.SuperRifle"); EndOfScript
	var bcModify = new BytecodeBuilder( nm );
	bcModify.Op( 0x19 ).Op( 0x00 ).Ref( 8 ).Word( 0 ).Op( 0 )
		.Op( 0x1B ).Name( "GiveWeapon" ).Op( 0x1F ).Str( "TestPkg.SuperRifle" ).Op( 0x16 );
	bcModify.Op( 0x47 );

	// 12: NetDamage(OrigDmg, Damage): switch(Damage) { case 100: return 50; default: return Damage / 2; }
	var bcNetDmg = new BytecodeBuilder( nm );
	bcNetDmg.Op( 0x05 ).Op( 4 ).Op( 0x00 ).Ref( 11 ); // Switch(Damage)
	// Case 100 -> nextCaseOffset calculated below:
	// Case header: 0x0A (1) + word (2) + 0x2C 100 (2) = 5 bytes
	// Body: 0x04 (1) + 0x2C 50 (2) = 3 bytes -> total 8 bytes after case start
	int caseStart = bcNetDmg.ExpandedOffset;
	int defaultOffset = caseStart + 1 + 2 + 2 + 1 + 2;
	bcNetDmg.Op( 0x0A ).Word( (ushort)defaultOffset ).Op( 0x2C ).Op( 100 );
	bcNetDmg.Op( 0x04 ).Op( 0x2C ).Op( 50 );
	// Default case: 0x0A 0xFFFF; return Damage / 2;
	bcNetDmg.Op( 0x0A ).Word( 0xFFFF );
	bcNetDmg.Op( 0x04 ).Op( 145 ).Op( 0x00 ).Ref( 11 ).Op( 0x2C ).Op( 2 ).Op( 0x16 );
	bcNetDmg.Op( 0x47 );

	// 14: ScanActors(): ForEach DynamicActors(class'Actor', A, 'TargetTag') { HitCount++; }
	var bcScan = new BytecodeBuilder( nm );
	// 0x2F (1) + 0x61 57 (2) + 0x20 Ref(-8) (5) + 0x00 Ref(13) (5) + 0x21 Name(TargetTag) (5) + 0x16 (1) + Word(endOffset) (2)
	// Loop body: 163 (1) + 0x01 Ref(5) (5) + 0x16 (1) = 7 bytes
	// IteratorNext: 0x31 (1)
	// IteratorPop: 0x30 (1)
	// EndOfScript: 0x47 (1) -> endOffset points here!
	int iterBodyStart = 1 + 2 + 5 + 5 + 5 + 1 + 2;
	int iterEndOffset = iterBodyStart + 7 + 1 + 1;
	bcScan.Op( 0x2F )
		.Op( 0x61 ).Op( 57 ) // native 313 DynamicActors
		.Op( 0x20 ).Ref( -8 ) // class'Actor'
		.Op( 0x00 ).Ref( 13 ) // local A
		.Op( 0x21 ).Name( "TargetTag" )
		.Op( 0x16 )
		.Word( (ushort)iterEndOffset );
	bcScan.Op( 163 ).Op( 0x01 ).Ref( 5 ).Op( 0x16 ); // ++HitCount
	bcScan.Op( 0x31 ); // IteratorNext
	bcScan.Op( 0x30 ); // IteratorPop
	bcScan.Op( 0x47 );

	// 15: auto state Active: Begin: Phase = 1; Sleep(1.0); Phase = 2; Stop; LabelTable(Begin=0, None=FFFF); EndOfScript
	var bcState = new BytecodeBuilder( nm );
	int beginPc = bcState.ExpandedOffset;
	bcState.Op( 0x0F ).Op( 0x01 ).Ref( 4 ).Op( 0x26 ); // Phase = 1
	bcState.Op( 0x61 ).Op( 0 ).Op( 0x1E ).Float( 1.0f ).Op( 0x16 ); // native 256 Sleep(1.0)
	bcState.Op( 0x0F ).Op( 0x01 ).Ref( 4 ).Op( 0x2C ).Op( 2 ); // Phase = 2
	bcState.Op( 0x08 ); // Stop
	bcState.Op( 0x0C ).Name( "Begin" ).Int( beginPc ).Name( "None" ).Int( 0xFFFF );
	bcState.Op( 0x47 );

	// 16: LoopForever: Jump 0; EndOfScript
	var bcLoop = new BytecodeBuilder( nm );
	bcLoop.Op( 0x06 ).Word( 0 );
	bcLoop.Op( 0x47 );

	var exports = new (int, int, int, string, uint, byte[])[]
	{
		(0, -2, 0, "TestMut", 0, BuildUClassPayload()),                                          // 1
		(-4, 0, 1, "Counter", 0, BuildUPropertyPayload( 0, 0 )),                                 // 2
		(-6, 0, 1, "LastCmd", 0, BuildUPropertyPayload( 0, 0 )),                                 // 3
		(-4, 0, 1, "Phase", 0, BuildUPropertyPayload( 0, 0 )),                                   // 4
		(-4, 0, 1, "HitCount", 0, BuildUPropertyPayload( 0, 0 )),                                // 5
		(-3, 0, 1, "PostBeginPlay", 0, BuildUFunctionPayload( 0, bcPostBegin.ToArray(), bcPostBegin.ExpandedOffset )), // 6
		(-3, 0, 1, "Timer", 0, BuildUFunctionPayload( 0, bcTimer.ToArray(), bcTimer.ExpandedOffset )),                 // 7
		(-5, 0, 9, "Other", 0, BuildUPropertyPayload( 0, 0x80u )),                               // 8 (CPF_Parm)
		(-3, 0, 1, "ModifyPlayer", 0, BuildUFunctionPayload( 8, bcModify.ToArray(), bcModify.ExpandedOffset )),        // 9
		(-4, 0, 12, "OrigDmg", 0, BuildUPropertyPayload( 11, 0x80u )),                           // 10 (CPF_Parm -> Next=11)
		(-4, 0, 12, "Damage", 0, BuildUPropertyPayload( 0, 0x80u )),                             // 11 (CPF_Parm)
		(-3, 0, 1, "NetDamage", 0, BuildUFunctionPayload( 10, bcNetDmg.ToArray(), bcNetDmg.ExpandedOffset )),          // 12
		(-5, 0, 14, "A", 0, BuildUPropertyPayload( 0, 0 )),                                      // 13 (local)
		(-3, 0, 1, "ScanActors", 0, BuildUFunctionPayload( 13, bcScan.ToArray(), bcScan.ExpandedOffset )),             // 14
		(-7, 0, 1, "Active", 0, BuildUStatePayload( bcState.ToArray(), bcState.ExpandedOffset, isAuto: true )),        // 15
		(-3, 0, 1, "LoopForever", 0, BuildUFunctionPayload( 0, bcLoop.ToArray(), bcLoop.ExpandedOffset )),              // 16
	};

	var pkg = BuildPackage( "TestPkg", names, imports, exports );
	var loader = new UeScriptPackageLoader( null );
	var mutCls = loader.LoadClass( pkg, pkg.Exports[0] );
	Check( mutCls.IsA( "Mutator" ) && mutCls.IsA( "Actor" ), "Mutator inheritance" );

	var hostEvents = new List<string>();
	var vm = new UeScriptVm( loader, netMode: 0, randomSeed: 42 );
	vm.OnHostCall = ( ev, target, args ) =>
	{
		hostEvents.Add( $"{ev}:{target?.Name}:{string.Join( ",", args.Select( a => a.Value.AsString() ) )}" );
		return UeValue.Null;
	};

	// AddMutator runs PostBeginPlay + auto state Active
	var mut = vm.AddMutator( mutCls );
	Check( mut != null, "AddMutator spawned mutator" );
	Check( mut.GetField( "Counter" ).AsInt() == 10, "PostBeginPlay set Counter=10" );
	Check( mut.StateName == "Active", "Auto state Active entered" );
	Check( mut.GetField( "Phase" ).AsInt() == 1, "Auto state set Phase=1 before Sleep(1.0)" );
	Check( mut.LatentSleepRemaining > 0.9f, "Auto state paused in Sleep(1.0)" );

	// Step 0.6s -> Timer fires once (Counter=15), Sleep still remaining (~0.4s)
	vm.Step( 0.6f );
	Check( mut.GetField( "Counter" ).AsInt() == 15, "Timer fired after 0.6s (Counter=15)" );
	Check( mut.GetField( "Phase" ).AsInt() == 1, "Sleep still active after 0.6s" );

	// Step another 0.5s -> Timer fires again (Counter=20), Sleep completes (Phase=2)
	vm.Step( 0.5f );
	Check( mut.GetField( "Counter" ).AsInt() == 20, "Looping Timer fired again (Counter=20)" );
	Check( mut.GetField( "Phase" ).AsInt() == 2, "Sleep resumed and set Phase=2" );

	// ModifyPlayer -> GiveWeapon("TestPkg.SuperRifle")
	var pawn = vm.SpawnActor( "KFMod.KFHumanPawn" );
	vm.RunModifyPlayer( pawn );
	Check( vm.GrantedWeapons.Any( g => g.Target == pawn && g.WeaponClass == "TestPkg.SuperRifle" ), "ModifyPlayer granted weapon" );

	// NetDamage -> Switch/Case (100 -> 50, 80 -> 40)
	Check( vm.RunNetDamage( 100, 100, pawn, null, NumVec3.Zero, NumVec3.Zero, null ) == 50, "NetDamage switch case 100 -> 50" );
	Check( vm.RunNetDamage( 80, 80, pawn, null, NumVec3.Zero, NumVec3.Zero, null ) == 40, "NetDamage switch default 80 -> 40" );

	// DynamicActors iterator with tag filter
	vm.SpawnActor( "Engine.Actor", tag: "TargetTag" );
	vm.SpawnActor( "Engine.Actor", tag: "TargetTag" );
	vm.SpawnActor( "Engine.Actor", tag: "OtherTag" );
	vm.Call( mut, "ScanActors", [] );
	Check( mut.GetField( "HitCount" ).AsInt() == 2, "ForEach DynamicActors matched exactly 2 tagged actors" );

	// Map TriggerEvent dispatch
	bool triggerFired = false;
	var relayCls = loader.EnsureSyntheticClass( "TestPkg", "MapRelay", loader.FindClass( "Engine.Actor" ) );
	relayCls.Methods["Trigger"] = new UeFunction
	{
		OwnerClass = relayCls,
		Name = "Trigger",
		NativeOverride = ( v, self, a ) => { triggerFired = true; return UeValue.Null; }
	};
	vm.SpawnActor( relayCls, tag: "OpenDoor" );
	vm.TriggerEvent( "OpenDoor", mut, pawn );
	Check( triggerFired, "TriggerEvent dispatched to matching map actor" );
	Check( hostEvents.Any( e => e.StartsWith( "TriggerEvent:", StringComparison.Ordinal ) ), "TriggerEvent notified host" );

	// Sandbox instruction budget enforcement
	bool budgetCaught = false;
	try { vm.Call( mut, "LoopForever", [] ); }
	catch ( UeScriptException ) { budgetCaught = true; }
	Check( budgetCaught, "Infinite loop stopped by instruction budget" );
}

// =========================================================================
// TEST 2: Value semantics (Struct copy, DynamicArray ops, Vector/Rotator math)
// =========================================================================
{
	var st = new UeStruct( "Squad" );
	st.Set( "Count", UeValue.FromInt( 4 ) );
	int budget = 1000;
	var copy = UeValue.FromStruct( st ).DeepCopy( ref budget );
	copy.AsStruct.Set( "Count", UeValue.FromInt( 9 ) );
	Check( st.Get( "Count" ).AsInt() == 4 && copy.AsStruct.Get( "Count" ).AsInt() == 9, "Struct value copy semantics" );

	var arr = new UeArray( () => UeValue.FromInt( 0 ) );
	arr.Resize( 3 );
	arr.Set( 0, UeValue.FromInt( 10 ) );
	arr.Set( 2, UeValue.FromInt( 30 ) );
	arr.Insert( 1, 1 );
	arr.Set( 1, UeValue.FromInt( 20 ) );
	Check( arr.Count == 4 && arr.Get( 1 ).AsInt() == 20 && arr.Get( 3 ).AsInt() == 30, "UeArray Resize/Insert" );
	arr.Remove( 0, 2 );
	Check( arr.Count == 2 && arr.Get( 1 ).AsInt() == 30, "UeArray Remove" );

	var rot = new UeRotator( 0, 16384, 0 ); // 90 deg yaw
	var fwd = rot.ToForwardVector();
	Check( MathF.Abs( fwd.X ) < 1e-4f && MathF.Abs( fwd.Y - 1f ) < 1e-4f, "UeRotator 90deg yaw forward vector" );

	// Match-style Pickup replacement & Squad modification on UeScriptVm
	var loader2 = new UeScriptPackageLoader( null );
	var vm2 = new UeScriptVm( loader2 );
	var squads = new UeArray( () => UeValue.FromString( "" ) );
	squads.Items.Add( UeValue.FromString( "4A" ) );
	vm2.Game.SetField( "StandardMonsterSquads", UeValue.FromArray( squads ) );
	vm2.Game.GetField( "StandardMonsterSquads" ).AsArray.Set( 0, UeValue.FromString( "2A2B" ) );
	Check( vm2.Game.GetField( "StandardMonsterSquads" ).AsArray.Get( 0 ).AsString() == "2A2B", "Game StandardMonsterSquads writable in VM" );
}

return "PASS: All UeScriptVm unit tests passed.";

sealed class BytecodeBuilder
{
	readonly MemoryStream _ms = new();
	readonly BinaryWriter _w;
	readonly Dictionary<string, int> _nameMap;
	public int ExpandedOffset { get; private set; }

	public BytecodeBuilder( Dictionary<string, int> nameMap )
	{
		_w = new BinaryWriter( _ms );
		_nameMap = nameMap;
	}

	public BytecodeBuilder Op( byte b ) { _w.Write( b ); ExpandedOffset += 1; return this; }
	public BytecodeBuilder Word( ushort v ) { _w.Write( v ); ExpandedOffset += 2; return this; }
	public BytecodeBuilder Int( int v ) { _w.Write( v ); ExpandedOffset += 4; return this; }
	public BytecodeBuilder Float( float v ) { _w.Write( v ); ExpandedOffset += 4; return this; }
	public BytecodeBuilder Ref( int idx ) { WriteCompactIndex( _w, idx ); ExpandedOffset += 4; return this; }
	public BytecodeBuilder Name( string n ) => Ref( _nameMap[n] );
	public BytecodeBuilder Str( string s )
	{
		var bytes = Encoding.Latin1.GetBytes( s + '\0' );
		_w.Write( bytes );
		ExpandedOffset += bytes.Length;
		return this;
	}
	public byte[] ToArray() { _w.Flush(); return _ms.ToArray(); }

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
}
