// Run with sbox-cli run_csharp with the UnrealEngine2 mount shaders loaded and GPU rendering enabled.
// Verifies UE2 gamma-space distance fog blending (vs s&box linear fog) and the per-renderer UeNoFog opt-out.
void Check( bool condition, string subject )
{
	if ( !condition ) throw new InvalidOperationException( subject );
}

var scene = new Scene();
try
{
	using var scope = scene.Push();
	var cam = scene.CreateObject().AddComponent<CameraComponent>();
	cam.IsMainCamera = true;
	cam.EnablePostProcessing = true;
	cam.DisableAntiAliasing = true;
	cam.FieldOfView = 60;
	cam.BackgroundColor = Color.Blue;
	cam.WorldPosition = Vector3.Zero;
	cam.WorldRotation = Rotation.LookAt( Vector3.Forward, Vector3.Up );

	// KFO-Transit ZoneInfo44: UE DistanceFogStart=-2500, DistanceFogEnd=5700 (* 0.75), Color sRGB(106, 63, 19).
	var fog = scene.CreateObject().AddComponent<Fog>( false );
	fog.FogEnabled = true;
	fog.DistanceEnabled = true;
	fog.HeightEnabled = false;
	fog.Mode = Sandbox.Rendering.FogMode.Distance;
	fog.DistanceMetric = Sandbox.Rendering.FogDistanceMetric.ViewDepth;
	fog.DistanceRange = new Vector2( -1875f, 4275f );
	fog.FalloffExponent = 1f;
	fog.MaximumOpacity = 1f;
	fog.ColorSource = FogColorSource.Constant;
	fog.Color = new Color32( 106, 63, 19 ).ToColor( true );
	fog.SunLightingEnabled = false;
	fog.SkyAffect = 0f;
	fog.Enabled = true;

	var mat = Material.Create( "ue2_gamma_fog_regression", "shaders/ue2.shader" );
	mat.Set( "g_tColor", Texture.Black );
	mat.Set( "g_vTintColor", new Vector4( 0f, 0f, 0f, 1f ) );
	mat.Set( "g_flUnlit", 1f );

	var panel = scene.CreateObject().AddComponent<ModelRenderer>();
	panel.Model = Model.Cube;
	panel.MaterialOverride = mat;
	panel.WorldScale = new Vector3( 2f );
	panel.WorldPosition = new Vector3( 175f, 0f, 0f ); // front face at X = 125 (t ~= 0.325)

	using var target = Texture.CreateRenderTarget().WithSize( 64, 64 ).WithFormat( ImageFormat.RGBA8888 ).Create();

	Color32 CaptureCenter()
	{
		for ( int i = 0; i < 6; i++ )
		{
			scene.EditorTick( 0.016f, 0.016f );
			Check( cam.RenderToTexture( target, new Sandbox.Rendering.ViewSetup { Time = 0.25f } ), "Offscreen render failed" );
		}
		using var bmp = target.GetBitmap();
		return bmp.GetPixels32()[32 * 64 + 32];
	}

	panel.Attributes.Set( "UeNoFog", false );
	var ue2Fog = CaptureCenter();

	panel.Attributes.Set( "UeNoFog", true );
	var ue2NoFog = CaptureCenter();

	panel.MaterialOverride = null;
	panel.Tint = Color.Black;
	panel.Attributes.Set( "UeNoFog", false );
	var linearFog = CaptureCenter();

	// At t ~= 0.325 against sRGB(106, 63, 19):
	//   UE2 gamma-space fog:  sRGB ~= (34, 20, 6)
	//   s&box linear fog:     sRGB ~= (61, 34, 7)
	Check( ue2Fog.r is >= 28 and <= 42 && ue2Fog.g is >= 15 and <= 27 && ue2Fog.b is >= 3 and <= 10,
		$"Expected UE2 gamma-space fog near (35,21,6), got {ue2Fog}" );
	Check( linearFog.r >= ue2Fog.r + 18,
		$"Expected UE2 gamma fog ({ue2Fog}) to stay substantially darker than linear fog ({linearFog})" );
	Check( ue2NoFog.r <= 2 && ue2NoFog.g <= 2 && ue2NoFog.b <= 2,
		$"Expected UeNoFog=true to suppress world fog completely, got {ue2NoFog}" );

	return $"PASS: UE2 gamma fog={ue2Fog} (vs linear={linearFog}), UeNoFog={ue2NoFog}";
}
finally { scene.Destroy(); }
