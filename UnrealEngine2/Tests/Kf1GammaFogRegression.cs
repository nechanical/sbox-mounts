// Run with sbox-cli run_csharp with the UnrealEngine2 mount shaders loaded and GPU rendering enabled.
// Verifies UE2 gamma-space distance fog blending (vs s&box linear fog), UeNoFog opt-out,
// and VS->PS F_BAKED_LIGHTING dispatch (0=Dynamic, 1=Lightmap, 2=VertexColor).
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

	// Verify VS->PS baked lighting dispatch (0=Dynamic, 1=Lightmap) and UV transforms on panel.
	fog.FogEnabled = false;
	var redLm = Texture.Create( 2, 2, ImageFormat.RGBA8888 ).WithStaticUsage()
		.WithData( new byte[] { 128, 0, 0, 255, 128, 0, 0, 255, 128, 0, 0, 255, 128, 0, 0, 255 } ).Finish();

	var matDyn = Material.Create( "ue2_reg_dyn", "shaders/ue2.shader" );
	matDyn.SetFeature( "F_BAKED_LIGHTING", 0 );
	matDyn.Set( "g_tColor", Texture.White );
	matDyn.Set( "g_tLightMap", redLm );
	panel.MaterialOverride = matDyn;
	var pxDyn = CaptureCenter();

	var matLm = Material.Create( "ue2_reg_lm", "shaders/ue2.shader" );
	matLm.SetFeature( "F_BAKED_LIGHTING", 1 );
	matLm.Set( "g_tColor", Texture.White );
	matLm.Set( "g_tLightMap", redLm );
	panel.MaterialOverride = matLm;
	var pxLm = CaptureCenter();

	// Verify UV transform via g_tUeUvTransforms (no S_UV_TRANSFORM static combo).
	var rbTex = Texture.Create( 2, 1, ImageFormat.RGBA8888 ).WithStaticUsage()
		.WithData( new byte[] { 255, 0, 0, 255, 0, 0, 255, 255 } ).Finish();
	var matUv = Material.Create( "ue2_reg_uv", "shaders/ue2.shader" );
	matUv.Set( "g_tColor", rbTex );
	matUv.Set( "g_flUnlit", 1f );
	matUv.Set( "g_flClampMode", 3f );
	Vector4[] MakeShift( float u ) => new[] { new Vector4( 6, 10, 0, 0 ), default, default, default, default, default, new Vector4( 1, 1, 0, -1 ), new Vector4( u, 0, 0, 0 ), default, default };
	var uvBlue = Texture.Create( 10, 1, ImageFormat.RGBA32323232F ).WithStaticUsage().WithData( MakeShift( 10f ) ).Finish();
	matUv.Set( "g_tUeUvTransforms", uvBlue );
	panel.MaterialOverride = matUv;
	var pxUvBlue = CaptureCenter();
	var uvRed = Texture.Create( 10, 1, ImageFormat.RGBA32323232F ).WithStaticUsage().WithData( MakeShift( -10f ) ).Finish();
	matUv.Set( "g_tUeUvTransforms", uvRed );
	var pxUvRed = CaptureCenter();

	// At t ~= 0.325 against sRGB(106, 63, 19):
	//   UE2 gamma-space fog:  sRGB ~= (34, 20, 6)
	//   s&box linear fog:     sRGB ~= (61, 34, 7)
	Check( ue2Fog.r is >= 28 and <= 42 && ue2Fog.g is >= 15 and <= 27 && ue2Fog.b is >= 3 and <= 10,
		$"Expected UE2 gamma-space fog near (35,21,6), got {ue2Fog}" );
	Check( linearFog.r >= ue2Fog.r + 18,
		$"Expected UE2 gamma fog ({ue2Fog}) to stay substantially darker than linear fog ({linearFog})" );
	Check( ue2NoFog.r <= 2 && ue2NoFog.g <= 2 && ue2NoFog.b <= 2,
		$"Expected UeNoFog=true to suppress world fog completely, got {ue2NoFog}" );
	Check( pxDyn.r < 10 && pxDyn.g < 10 && pxDyn.b < 10,
		$"Expected F_BAKED_LIGHTING=0 dark without lights, got {pxDyn}" );
	Check( pxLm.r > 200 && pxLm.g < 20 && pxLm.b < 20,
		$"Expected F_BAKED_LIGHTING=1 red lightmap, got {pxLm}" );
	Check( pxUvBlue.b > 200 && pxUvBlue.r < 30 && pxUvRed.r > 200 && pxUvRed.b < 30,
		$"Expected UV transform blue/red flip, got blue={pxUvBlue}, red={pxUvRed}" );

	return $"PASS: UE2 gamma fog={ue2Fog} (vs linear={linearFog}), UeNoFog={ue2NoFog}, dyn={pxDyn}, lm={pxLm}, uv=({pxUvBlue},{pxUvRed})";
}
finally { scene.Destroy(); }
