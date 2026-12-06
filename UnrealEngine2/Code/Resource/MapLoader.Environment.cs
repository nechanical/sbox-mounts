using Sandbox.Rendering;
using UnrealEngine2.Unreal;

namespace UnrealEngine2;

public sealed partial class MapLoader
{
	// Ambient cube faces in s&box LightProbeVolume layer order: +X, +Y, +Z, -X, -Y, -Z
	static readonly Vector3[] ProbeAxes =
	[
		Vector3.Forward,
		Vector3.Left,
		Vector3.Up,
		Vector3.Backward,
		Vector3.Right,
		Vector3.Down
	];

	const float MinWorldAmbientLuminance = 0.26f;
	const float MinSkyboxAmbientLuminance = 0.30f;
	const float MaxAmbientLuminance = 0.6f;
	const float MinDynamicProbeLinear = 0.015f;
	static readonly Color DefaultAmbient = new( 0.16f, 0.18f, 0.22f );

	internal sealed record DecodedLightMap( int Width, int Height, byte[] Rgba, Texture GpuTexture );
	internal readonly record struct BakedLightSample( Vector3 Position, Vector3 Normal, Vector3 GammaRgb );

	static float Luminance( Color c ) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

	static float SrgbToLinearHdr( float v )
	{
		v = Math.Clamp( v, 0f, 3f );
		return v <= 0.04045f ? v / 12.92f : MathF.Pow( (v + 0.055f) / 1.055f, 2.4f );
	}

	static Color WithLuminanceFloor( Color c, float minLum, float maxLum )
	{
		float lum = Luminance( c );
		if ( lum < 1e-4f )
			return DefaultAmbient * (minLum / Luminance( DefaultAmbient ));

		if ( lum < minLum )
		{
			var lifted = c * (minLum / lum);
			var grey = new Color( minLum, minLum, minLum );
			c = Color.Lerp( lifted, grey, 0.5f );
		}
		else if ( lum > maxLum )
		{
			c *= maxLum / lum;
		}

		return new Color( Math.Clamp( c.r, 0f, 1f ), Math.Clamp( c.g, 0f, 1f ), Math.Clamp( c.b, 0f, 1f ), 1f );
	}

	static Color ZoneAmbient( UnrealZoneFog fog, float minLum )
	{
		var ambient = DefaultAmbient;
		if ( fog != null && fog.AmbientBrightness > 0 )
		{
			var hue = UnrealMath.FromUnrealHsv( fog.AmbientHue, fog.AmbientSaturation );
			float scale = fog.AmbientBrightness / 128f;
			ambient = new Color( hue.r * scale, hue.g * scale, hue.b * scale );
		}
		return WithLuminanceFloor( ambient, minLum, MaxAmbientLuminance );
	}

	DecodedLightMap[] BuildBspLightMaps( UnrealLevelData level, bool onlySkyZone, List<BakedLightSample> probeSamples )
	{
		var bsp = level.WorldBsp;
		if ( bsp == null || bsp.LightMapTextures.Length == 0 || bsp.Sections.Length == 0 )
			return null;

		var usedTextures = new HashSet<int>();
		var lmIndexToZone = new Dictionary<int, byte>();
		foreach ( var node in bsp.Nodes )
		{
			if ( node.NumVertices < 3 || node.SectionIndex < 0 || node.SectionIndex >= bsp.Sections.Length ) continue;
			bool inSky = IsBspNodeInSkyZone( level.SkyZone, node );
			if ( onlySkyZone != inSky ) continue;

			var sec = bsp.Sections[node.SectionIndex];
			if ( sec.LightMapTextureIndex >= 0 && sec.LightMapTextureIndex < bsp.LightMapTextures.Length )
				usedTextures.Add( sec.LightMapTextureIndex );
			if ( node.LightMapIndex >= 0 && !lmIndexToZone.ContainsKey( node.LightMapIndex ) )
				lmIndexToZone[node.LightMapIndex] = node.Zone1 != 0 ? node.Zone1 : node.Zone0;
		}

		if ( usedTextures.Count == 0 )
			return null;

		Dictionary<int, UnrealLightActor> lightsByRef = null;
		Dictionary<byte, UnrealZoneFog> zonesByNumber = null;
		var result = new DecodedLightMap[bsp.LightMapTextures.Length];

		const int MaxLightMapAtlasSide = 4096;
		long remainingAtlasBytes = 512L * 1024 * 1024;
		foreach ( int t in usedTextures )
		{
			try
			{
				var lmt = bsp.LightMapTextures[t];
				int w = Math.Clamp( lmt.Width > 0 ? lmt.Width : 512, 1, MaxLightMapAtlasSide );
				int h = Math.Clamp( lmt.Height > 0 ? lmt.Height : 512, 1, MaxLightMapAtlasSide );
				long rgbaBytes = (long)w * h * 4L;
				if ( rgbaBytes > remainingAtlasBytes ) continue;
				remainingAtlasBytes -= rgbaBytes;
				byte[] rgba = null;

				if ( lmt.Mip0Data.Length > 0 && lmt.Format is UnrealTextureFormat.DXT3 or UnrealTextureFormat.DXT1 )
				{
					rgba = DecodeDxtLightMap( lmt.Mip0Data, w, h, isDxt3: lmt.Format == UnrealTextureFormat.DXT3 );
				}
				else if ( lmt.Format == UnrealTextureFormat.RGBA8 && lmt.Mip0Data.Length >= rgbaBytes )
				{
					rgba = new byte[rgbaBytes];
					int pixelCount = w * h;
					for ( int p = 0; p < pixelCount; p++ )
					{
						rgba[p * 4 + 0] = lmt.Mip0Data[p * 4 + 2];
						rgba[p * 4 + 1] = lmt.Mip0Data[p * 4 + 1];
						rgba[p * 4 + 2] = lmt.Mip0Data[p * 4 + 0];
						rgba[p * 4 + 3] = 255;
					}
				}
				else if ( bsp.LightMaps.Length > 0 )
				{
					// Community maps saved without pre-compressed DXT lightmaps (e.g. KF-Clandestine, KF-Forgotten, KF-Hell)
					// carry per-light raytraced visibility bitmasks in FLightMap.Bitmaps; rasterize them into the atlas.
					lightsByRef ??= level.Lights.GroupBy( l => l.ExportObjectRef ).ToDictionary( g => g.Key, g => g.First() );
					zonesByNumber ??= BuildZoneLookup( bsp, level.ZoneFogs );
					rgba = SynthesizeLightMapAtlas( bsp, t, w, h, lightsByRef, zonesByNumber, level.Fog, lmIndexToZone );
				}

				if ( rgba == null )
					continue;

				var tex = Texture.Create( w, h, ImageFormat.RGBA8888 )
					.WithName( $"{ModelPrefix}/lm/{t}" )
					.WithStaticUsage()
					.WithData( rgba )
					.Finish();
				_generatedTextures.Add( tex );
				result[t] = new DecodedLightMap( w, h, rgba, tex );
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Skipping BSP lightmap {t} in {_mapName}: {ex.Message}" );
			}
		}

		if ( !onlySkyZone && probeSamples != null && bsp.LightMaps.Length > 0 )
		{
			var sampled = new HashSet<int>();
			foreach ( var node in bsp.Nodes )
			{
				if ( node.NumVertices < 3 || node.LightMapIndex < 0 || node.LightMapIndex >= bsp.LightMaps.Length ) continue;
				if ( IsBspNodeInSkyZone( level.SkyZone, node ) ) continue;
				if ( !sampled.Add( node.LightMapIndex ) ) continue;

				var lm = bsp.LightMaps[node.LightMapIndex];
				if ( lm.TextureIndex < 0 || lm.TextureIndex >= result.Length ) continue;
				var decoded = result[lm.TextureIndex];
				if ( decoded == null || lm.SizeX <= 0 || lm.SizeY <= 0 ) continue;

				var surf = node.SurfIndex >= 0 && node.SurfIndex < bsp.Surfs.Length ? bsp.Surfs[node.SurfIndex] : default;
				var rawNrm = surf.NormalIndex >= 0 && surf.NormalIndex < bsp.Vectors.Length
					? bsp.Vectors[surf.NormalIndex]
					: new UVec3( surf.Plane.X, surf.Plane.Y, surf.Plane.Z );
				var nrm = UnrealMath.ToDirection( rawNrm ).Normal;
				if ( nrm.LengthSquared < 0.001f ) nrm = Vector3.Up;

				int clampedSizeX = Math.Min( lm.SizeX, decoded.Width );
				int clampedSizeY = Math.Min( lm.SizeY, decoded.Height );
				int stepX = Math.Max( 1, clampedSizeX / 2 );
				int stepY = Math.Max( 1, clampedSizeY / 2 );
				for ( int ly = stepY / 2; ly < clampedSizeY; ly += stepY )
				{
					int ay = Math.Clamp( lm.OffsetY + ly, 0, decoded.Height - 1 );
					for ( int lx = stepX / 2; lx < clampedSizeX; lx += stepX )
					{
						int ax = Math.Clamp( lm.OffsetX + lx, 0, decoded.Width - 1 );
						int off = (ay * decoded.Width + ax) * 4;
						var gamma = new Vector3(
							decoded.Rgba[off] / 255f,
							decoded.Rgba[off + 1] / 255f,
							decoded.Rgba[off + 2] / 255f );

						var uePos = new UVec3(
							lm.Base.X + lx * lm.AxisX.X + ly * lm.AxisY.X,
							lm.Base.Y + lx * lm.AxisX.Y + ly * lm.AxisY.Y,
							lm.Base.Z + lx * lm.AxisX.Z + ly * lm.AxisY.Z );
						probeSamples.Add( new BakedLightSample( UnrealMath.ToPosition( uePos ), nrm, gamma ) );
					}
				}
			}
		}

		return result;
	}

	static byte[] DecodeDxtLightMap( byte[] data, int w, int h, bool isDxt3 )
	{
		if ( w <= 0 || h <= 0 || w > 4096 || h > 4096 )
			return null;
		int blockSize = isDxt3 ? 16 : 8;
		int bw = (w + 3) >> 2;
		int bh = (h + 3) >> 2;
		if ( (long)data.Length < (long)bw * bh * blockSize )
			return null;

		var rgba = new byte[(long)w * h * 4L];
		Span<(byte r, byte g, byte b)> pal = stackalloc (byte, byte, byte)[4];

		for ( int by = 0; by < bh; by++ )
		{
			for ( int bx = 0; bx < bw; bx++ )
			{
				int off = (by * bw + bx) * blockSize + (isDxt3 ? 8 : 0);
				ushort c0 = (ushort)(data[off] | (data[off + 1] << 8));
				ushort c1 = (ushort)(data[off + 2] | (data[off + 3] << 8));
				uint bits = (uint)(data[off + 4] | (data[off + 5] << 8) | (data[off + 6] << 16) | (data[off + 7] << 24));

				pal[0] = Unpack565( c0 );
				pal[1] = Unpack565( c1 );
				if ( isDxt3 || c0 > c1 )
				{
					pal[2] = ((byte)((2 * pal[0].r + pal[1].r) / 3), (byte)((2 * pal[0].g + pal[1].g) / 3), (byte)((2 * pal[0].b + pal[1].b) / 3));
					pal[3] = ((byte)((pal[0].r + 2 * pal[1].r) / 3), (byte)((pal[0].g + 2 * pal[1].g) / 3), (byte)((pal[0].b + 2 * pal[1].b) / 3));
				}
				else
				{
					pal[2] = ((byte)((pal[0].r + pal[1].r) / 2), (byte)((pal[0].g + pal[1].g) / 2), (byte)((pal[0].b + pal[1].b) / 2));
					pal[3] = (0, 0, 0);
				}

				for ( int py = 0; py < 4; py++ )
				{
					int dy = by * 4 + py;
					if ( dy >= h ) break;
					for ( int px = 0; px < 4; px++ )
					{
						int dx = bx * 4 + px;
						if ( dx >= w ) break;
						int idx = (int)((bits >> (2 * (py * 4 + px))) & 3);
						int dst = (dy * w + dx) * 4;
						rgba[dst + 0] = pal[idx].r;
						rgba[dst + 1] = pal[idx].g;
						rgba[dst + 2] = pal[idx].b;
						rgba[dst + 3] = 255;
					}
				}
			}
		}

		return rgba;

		static (byte r, byte g, byte b) Unpack565( ushort c ) => (
			(byte)(((c >> 11) & 31) * 255 / 31),
			(byte)(((c >> 5) & 63) * 255 / 63),
			(byte)((c & 31) * 255 / 31)
		);
	}

	static Dictionary<byte, UnrealZoneFog> BuildZoneLookup( UnrealBspModel bsp, List<UnrealZoneFog> zones )
	{
		var byRef = new Dictionary<int, UnrealZoneFog>();
		var byNum = new Dictionary<byte, UnrealZoneFog>();
		foreach ( var z in zones )
		{
			byRef[z.ExportObjectRef] = z;
			if ( z.IsLevelInfo ) byNum[0] = z;
			else if ( z.RegionZoneNumber is > 0 and < 64 ) byNum[z.RegionZoneNumber] = z;
		}
		if ( bsp?.ZoneActors != null )
		{
			for ( int i = 0; i < bsp.ZoneActors.Length && i < 64; i++ )
			{
				if ( byRef.TryGetValue( bsp.ZoneActors[i], out var z ) )
					byNum[(byte)i] = z;
			}
		}
		return byNum;
	}

	static byte[] SynthesizeLightMapAtlas(
		UnrealBspModel bsp,
		int texIndex,
		int width,
		int height,
		Dictionary<int, UnrealLightActor> lightsByRef,
		Dictionary<byte, UnrealZoneFog> zonesByNumber,
		UnrealZoneFog fallbackZone,
		Dictionary<int, byte> lmIndexToZone )
	{
		var rgba = new byte[width * height * 4];
		var written = new bool[width * height];
		for ( int i = 3; i < rgba.Length; i += 4 ) rgba[i] = 255;

		for ( int lmIdx = 0; lmIdx < bsp.LightMaps.Length; lmIdx++ )
		{
			var lm = bsp.LightMaps[lmIdx];
			if ( lm.TextureIndex != texIndex || lm.SizeX <= 0 || lm.SizeY <= 0 )
				continue;

			UVec3 surfNrm = new( 0, 0, 1 );
			if ( lm.SurfIndex >= 0 && lm.SurfIndex < bsp.Surfs.Length )
			{
				var surf = bsp.Surfs[lm.SurfIndex];
				var raw = surf.NormalIndex >= 0 && surf.NormalIndex < bsp.Vectors.Length
					? bsp.Vectors[surf.NormalIndex]
					: new UVec3( surf.Plane.X, surf.Plane.Y, surf.Plane.Z );
				float len = MathF.Sqrt( raw.X * raw.X + raw.Y * raw.Y + raw.Z * raw.Z );
				if ( len > 1e-4f ) surfNrm = new UVec3( raw.X / len, raw.Y / len, raw.Z / len );
			}

			var zone = lmIndexToZone.TryGetValue( lmIdx, out byte zn ) && zonesByNumber.TryGetValue( zn, out var zf )
				? zf
				: fallbackZone;
			Vector3 amb = Vector3.Zero;
			if ( zone != null && zone.AmbientBrightness > 0 )
			{
				var hc = UnrealMath.FromUnrealHsv( zone.AmbientHue, zone.AmbientSaturation );
				float s = (zone.AmbientBrightness / 255f) * 0.5f;
				amb = new Vector3( hc.r * s, hc.g * s, hc.b * s );
			}

			int sizeX = Math.Min( lm.SizeX, width );
			int sizeY = Math.Min( lm.SizeY, height );
			int minY = Math.Max( 0, -lm.OffsetY );
			int maxY = Math.Min( sizeY, height - lm.OffsetY );
			int minX = Math.Max( 0, -lm.OffsetX );
			int maxX = Math.Min( sizeX, width - lm.OffsetX );
			if ( minX >= maxX || minY >= maxY )
				continue;

			for ( int y = minY; y < maxY; y++ )
			{
				int ay = lm.OffsetY + y;

				for ( int x = minX; x < maxX; x++ )
				{
					int ax = lm.OffsetX + x;

					float px = lm.Base.X + x * lm.AxisX.X + y * lm.AxisY.X;
					float py = lm.Base.Y + x * lm.AxisX.Y + y * lm.AxisY.Y;
					float pz = lm.Base.Z + x * lm.AxisX.Z + y * lm.AxisY.Z;
					Vector3 sum = amb;

					foreach ( var bm in lm.Bitmaps )
					{
						if ( x < bm.MinX || x > bm.MaxX || y < bm.MinY || y > bm.MaxY ) continue;
						int bx = x - bm.MinX;
						int by = y - bm.MinY;
						int byteIdx = by * bm.Stride + (bx >> 3);
						if ( byteIdx < 0 || byteIdx >= bm.Bits.Length ) continue;
						if ( (bm.Bits[byteIdx] & (1 << (bx & 7))) == 0 ) continue;
						if ( !lightsByRef.TryGetValue( bm.LightActorRef, out var light ) ) continue;
						if ( light.Brightness <= 0f ) continue;

						float atten;
						float ndotl;
						if ( light.IsSunlight )
						{
							var dir = UnrealForward( light.Rotation );
							ndotl = MathF.Max( 0f, -(surfNrm.X * dir.X + surfNrm.Y * dir.Y + surfNrm.Z * dir.Z) );
							atten = 1f;
						}
						else
						{
							float worldRadius = MathF.Max( 1f, light.Radius * 25f );
							float dx = light.Location.X - px;
							float dy = light.Location.Y - py;
							float dz = light.Location.Z - pz;
							float distSq = dx * dx + dy * dy + dz * dz;
							float radSq = worldRadius * worldRadius;
							if ( distSq >= radSq ) continue;

							float dist = MathF.Sqrt( distSq );
							float invDist = dist > 1e-4f ? 1f / dist : 0f;
							float lx = dx * invDist, ly = dy * invDist, lz = dz * invDist;
							float ratio = dist / worldRadius;
							atten = 1f - ratio * ratio;

							if ( light.IsSpotlight )
							{
								var dir = UnrealForward( light.Rotation );
								float cosAngle = -(lx * dir.X + ly * dir.Y + lz * dir.Z);
								float minCos = 1f - light.LightCone / 256f;
								if ( cosAngle <= minCos ) continue;
								atten *= Math.Clamp( (cosAngle - minCos) / MathF.Max( 0.01f, 1f - minCos ), 0f, 1f );
							}

							ndotl = light.LightEffect == 13
								? 1f
								: MathF.Max( 0f, surfNrm.X * lx + surfNrm.Y * ly + surfNrm.Z * lz );
						}

						if ( ndotl <= 0f || atten <= 0f ) continue;
						var col = UnrealMath.FromUnrealHsv( light.Hue, light.Saturation );
						float intensity = (light.Brightness / 128f) * atten * ndotl;
						sum += new Vector3( col.r * intensity, col.g * intensity, col.b * intensity );
					}

					int pIdx = ay * width + ax;
					written[pIdx] = true;
					int dst = pIdx * 4;
					rgba[dst + 0] = (byte)Math.Clamp( (int)MathF.Round( sum.x * 255f ), 0, 255 );
					rgba[dst + 1] = (byte)Math.Clamp( (int)MathF.Round( sum.y * 255f ), 0, 255 );
					rgba[dst + 2] = (byte)Math.Clamp( (int)MathF.Round( sum.z * 255f ), 0, 255 );
					rgba[dst + 3] = 255;
				}
			}

			// 1-texel gutter pad into unwritten neighbor pixels so bilinear filtering doesn't bleed black borders
			int padMinY = Math.Max( -1, -lm.OffsetY );
			int padMaxY = Math.Min( sizeY, height - 1 - lm.OffsetY );
			int padMinX = Math.Max( -1, -lm.OffsetX );
			int padMaxX = Math.Min( sizeX, width - 1 - lm.OffsetX );
			for ( int y = padMinY; y <= padMaxY; y++ )
			{
				int ay = lm.OffsetY + y;
				int sy = Math.Clamp( lm.OffsetY + Math.Clamp( y, 0, sizeY - 1 ), 0, height - 1 );
				for ( int x = padMinX; x <= padMaxX; x++ )
				{
					if ( x >= 0 && x < sizeX && y >= 0 && y < sizeY ) continue;
					int ax = lm.OffsetX + x;
					int pIdx = ay * width + ax;
					if ( written[pIdx] ) continue;
					int sx = Math.Clamp( lm.OffsetX + Math.Clamp( x, 0, sizeX - 1 ), 0, width - 1 );
					int src = (sy * width + sx) * 4;
					int dst = pIdx * 4;
					rgba[dst + 0] = rgba[src + 0];
					rgba[dst + 1] = rgba[src + 1];
					rgba[dst + 2] = rgba[src + 2];
					rgba[dst + 3] = 255;
				}
			}
		}

		return rgba;

		static UVec3 UnrealForward( URotator rot )
		{
			const float toRad = MathF.Tau / 65536f;
			float sp = MathF.Sin( rot.Pitch * toRad );
			float cp = MathF.Cos( rot.Pitch * toRad );
			float sy = MathF.Sin( rot.Yaw * toRad );
			float cy = MathF.Cos( rot.Yaw * toRad );
			return new UVec3( cp * cy, cp * sy, sp );
		}
	}

	void BuildLights( UnrealLevelData level, List<BakedLightSample> probeSamples )
	{
		bool builtProbes = probeSamples != null && probeSamples.Count > 0 && BuildLightProbeVolume( level, probeSamples );

		// Dynamic actors outside all probe volumes (or on maps with no baked lighting) fall back to AmbientLight.
		// Baked BSP, StaticMeshes, and Terrain set AmbientOcclusion = 0, so indirect ambient never double-lights them.
		var ambGo = new GameObject( true, "WorldAmbient" ) { IsStatic = true };
		var amb = ambGo.AddComponent<AmbientLight>();
		amb.Color = builtProbes
			? new Color( 0.02f, 0.02f, 0.025f, 1f )
			: ZoneAmbient( level.Fog, MinWorldAmbientLuminance );

		GameObject parent = null;
		GameObject bakedSpotlights = null;
		foreach ( var light in level.Lights )
		{
			if ( light.LightType == 0 || !(light.Brightness > 0f && light.Radius > 0f) || light.IsSunlight
				|| IsInSkyZone( level.SkyZone, light.RegionZoneRef, light.RegionZoneNumber ) ) continue;
			bool dynamic = light.IsDynamicLight || light.LightType > 1
				|| string.Equals( light.ClassName, "TriggerLight", StringComparison.OrdinalIgnoreCase );
			bool enableRuntime = !builtProbes || dynamic;
			// Keep authored spotlights addressable by name so their cone and direction can be inspected or previewed.
			if ( !enableRuntime && !light.IsSpotlight ) continue;

			parent ??= new GameObject( true, "MapLights" ) { IsStatic = true };
			if ( !enableRuntime )
				bakedSpotlights ??= new GameObject( false, "BakedSpotlights" ) { Parent = parent, IsStatic = true };
			var go = new GameObject( true, light.Name )
			{
				Parent = enableRuntime ? parent : bakedSpotlights,
				WorldPosition = UnrealMath.ToPosition( light.Location ),
				WorldRotation = UnrealMath.ToRotation( light.Rotation )
			};
			float radius = MathF.Max( 1f, light.Radius * 25f * UnrealMath.UnitScale );
			Light runtime;
			if ( light.IsSpotlight )
			{
				var spot = go.AddComponent<SpotLight>( false );
				spot.Radius = radius;
				spot.ConeOuter = MathF.Acos( Math.Clamp( 1f - light.LightCone / 256f, -1f, 1f ) ) * (180f / MathF.PI);
				spot.ConeInner = spot.ConeOuter * 0.5f;
				runtime = spot;
			}
			else
			{
				var point = go.AddComponent<PointLight>( false );
				point.Radius = radius;
				runtime = point;
			}
			var rgb = UnrealMath.FromUnrealHsv( light.Hue, light.Saturation );
			float brightness = Math.Clamp( light.Brightness / 128f, 0f, 4f );
			runtime.LightColor = new Color( SrgbToLinearHdr( rgb.r ) * brightness,
				SrgbToLinearHdr( rgb.g ) * brightness, SrgbToLinearHdr( rgb.b ) * brightness, 1f );
			runtime.Shadows = false;
			runtime.Enabled = true;
			if ( light.TriggerMode is "triggertoggle" or "triggerturnson" or "triggerturnsoff" or "triggercontrol" )
			{
				var receiver = go.AddComponent<UeTriggerLight>();
				receiver.Tag = light.Tag; receiver.Mode = light.TriggerMode; receiver.InitiallyOn = light.InitiallyOn;
				receiver.Duration = light.ChangeTime; receiver.DelayFullOn = light.DelayFullOn;
				receiver.FullColor = runtime.LightColor;
				receiver.RestoreInitialState();
			}
		}
	}

	bool BuildLightProbeVolume( UnrealLevelData level, List<BakedLightSample> samples )
	{
		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var s in samples )
		{
			min = Vector3.Min( min, s.Position );
			max = Vector3.Max( max, s.Position );
		}
		foreach ( var ps in level.PlayerStarts )
		{
			var p = UnrealMath.ToPosition( ps.Location );
			min = Vector3.Min( min, p );
			max = Vector3.Max( max, p );
		}

		if ( min.x >= max.x || min.y >= max.y || min.z >= max.z )
			return false;

		var bounds = new BBox( min, max ).Grow( 96f );
		var extent = bounds.Size;
		int nx = Math.Clamp( (int)MathF.Ceiling( extent.x / 112f ), 2, 48 );
		int ny = Math.Clamp( (int)MathF.Ceiling( extent.y / 112f ), 2, 48 );
		int nz = Math.Clamp( (int)MathF.Ceiling( extent.z / 96f ), 2, 24 );

		const float hashCell = 192f;
		var spatial = new Dictionary<(int, int, int), List<int>>();
		for ( int i = 0; i < samples.Count; i++ )
		{
			var p = samples[i].Position;
			var key = ((int)MathF.Floor( p.x / hashCell ), (int)MathF.Floor( p.y / hashCell ), (int)MathF.Floor( p.z / hashCell ));
			if ( !spatial.TryGetValue( key, out var list ) )
				spatial[key] = list = new List<int>( 8 );
			list.Add( i );
		}

		// Compute map-wide average as a gentle fallback for empty void cells
		Vector3 globalAvgGamma = Vector3.Zero;
		foreach ( var s in samples ) globalAvgGamma += s.GammaRgb;
		globalAvgGamma /= samples.Count;

		int probes = nx * ny * nz;
		var data = new byte[probes * 6 * 8];
		var spacing = extent / new Vector3( nx, ny, nz );
		Span<Vector3> faceAccum = stackalloc Vector3[6];
		Span<float> faceWeight = stackalloc float[6];

		for ( int z = 0; z < nz; z++ )
		{
			float pz = bounds.Mins.z + (z + 0.5f) * spacing.z;
			int cz = (int)MathF.Floor( pz / hashCell );
			for ( int y = 0; y < ny; y++ )
			{
				float py = bounds.Mins.y + (y + 0.5f) * spacing.y;
				int cy = (int)MathF.Floor( py / hashCell );
				for ( int x = 0; x < nx; x++ )
				{
					float px = bounds.Mins.x + (x + 0.5f) * spacing.x;
					int cx = (int)MathF.Floor( px / hashCell );
					var probePos = new Vector3( px, py, pz );

					faceAccum.Clear();
					faceWeight.Clear();
					int found = 0;

					for ( int radius = 1; radius <= 2 && found == 0; radius++ )
					{
						float maxDist = radius * hashCell * 1.5f;
						float maxDistSq = maxDist * maxDist;

						for ( int dz = -radius; dz <= radius; dz++ )
						for ( int dy = -radius; dy <= radius; dy++ )
						for ( int dx = -radius; dx <= radius; dx++ )
						{
							if ( !spatial.TryGetValue( (cx + dx, cy + dy, cz + dz), out var bucket ) )
								continue;

							foreach ( int idx in bucket )
							{
								var sample = samples[idx];
								var delta = sample.Position - probePos;
								float distSq = delta.LengthSquared;
								if ( distSq > maxDistSq ) continue;

								float baseW = 1f / (distSq + 64f * 64f);
								Vector3 dir = distSq > 1e-4f ? delta / MathF.Sqrt( distSq ) : Vector3.Up;
								if ( distSq > 16f )
								{
									float facing = Vector3.Dot( sample.Normal, -dir );
									baseW *= Math.Clamp( facing * 0.65f + 0.35f, 0.05f, 1f );
								}
								found++;

								for ( int face = 0; face < 6; face++ )
								{
									float dirFactor = 0.08f + 0.92f * MathF.Max( 0f, Vector3.Dot( dir, ProbeAxes[face] ) );
									float w = baseW * dirFactor;
									faceAccum[face] += sample.GammaRgb * w;
									faceWeight[face] += w;
								}
							}
						}
					}

					int probeIndex = x + nx * (y + ny * z);
					for ( int face = 0; face < 6; face++ )
					{
						Vector3 gamma = faceWeight[face] > 1e-6f
							? faceAccum[face] / faceWeight[face]
							: globalAvgGamma;

						// Subtle top-down directional shaping (face 2 = +Z up, face 5 = -Z down)
						// so dynamic characters/doors read with 3D form even in uniform corridors.
						float verticalShade = face == 2 ? 1.15f : (face == 5 ? 0.55f : 0.92f);

						// Match UE2 MODULATE2X brightness and convert gamma -> linear for s&box shading
						float r = MathF.Max( MinDynamicProbeLinear, SrgbToLinearHdr( gamma.x * 2f * verticalShade ) );
						float g = MathF.Max( MinDynamicProbeLinear, SrgbToLinearHdr( gamma.y * 2f * verticalShade ) );
						float b = MathF.Max( MinDynamicProbeLinear, SrgbToLinearHdr( gamma.z * 2f * verticalShade ) );

						int offset = (face * probes + probeIndex) * 8;
						BitConverter.TryWriteBytes( data.AsSpan( offset + 0, 2 ), (Half)r );
						BitConverter.TryWriteBytes( data.AsSpan( offset + 2, 2 ), (Half)g );
						BitConverter.TryWriteBytes( data.AsSpan( offset + 4, 2 ), (Half)b );
						BitConverter.TryWriteBytes( data.AsSpan( offset + 6, 2 ), (Half)1f );
					}
				}
			}
		}

		string probeName = $"{ModelPrefix}/lightprobes";
		var probeTex = Texture.CreateVolume( nx, ny, nz * 6, ImageFormat.RGBA16161616F )
			.WithName( probeName ).WithStaticUsage().WithData( data ).Finish();
		var indicesTex = Texture.CreateVolume( 1, 1, 1, ImageFormat.RGBA8888 )
			.WithName( $"{probeName}/indices" ).WithStaticUsage().WithData( [255, 255, 255, 255] ).Finish();
		var scalarsTex = Texture.CreateVolume( 1, 1, 1, ImageFormat.RGBA16161616F )
			.WithName( $"{probeName}/scalars" ).WithStaticUsage().WithData( new byte[8] ).Finish();

		_generatedTextures.Add( probeTex );
		_generatedTextures.Add( indicesTex );
		_generatedTextures.Add( scalarsTex );

		var go = new GameObject( false, "WorldLightProbes" )
		{
			IsStatic = true,
			LocalPosition = bounds.Center
		};
		var volume = go.AddComponent<LightProbeVolume>();
		volume.Bounds = new BBox( bounds.Mins - bounds.Center, bounds.Maxs - bounds.Center );
		volume.Priority = 0;
		volume.Texture = probeTex;
		volume.IndicesTexture = indicesTex;
		volume.ScalarsTexture = scalarsTex;
		go.Enabled = true;
		return true;
	}

	void BuildSkyLights( UnrealSkyZone sky, GameObject parent )
	{
		// Baked skybox BSP and StaticMeshes carry their own lightmaps/vertex colors (with AmbientOcclusion = 0);
		// provide ambient fill for any unbaked skybox objects without adding a global DirectionalLight.
		Color skyAmbient = ZoneAmbient( sky?.Fog, MinSkyboxAmbientLuminance );
		var ambGo = new GameObject( true, "SkyAmbient" ) { Parent = parent, IsStatic = true };
		var amb = ambGo.AddComponent<AmbientLight>();
		amb.Color = skyAmbient;
	}

	static UeFogZone FogSettings( UnrealZoneFog zone, byte index ) => new()
	{
		Name = zone.Name,
		Index = index,
		Enabled = zone.HasDistanceFog && zone.FogEnd > zone.FogStart,
		ClearToFogColor = zone.ClearToFogColor,
		Color = new Color32( zone.FogColor.R, zone.FogColor.G, zone.FogColor.B ).ToColor( true ),
		Range = new Vector2( zone.FogStart, zone.FogEnd ) * UnrealMath.UnitScale
	};

	static Fog CreateFogComponent( GameObject owner, UeFogZone settings, bool enabled )
	{
		var f = owner.AddComponent<Fog>( false );
		f.FogEnabled = settings.Enabled;
		f.DistanceEnabled = true;
		f.Mode = FogMode.Distance;
		f.DistanceMetric = FogDistanceMetric.ViewDepth;

		f.DistanceRange = settings.Range.y > settings.Range.x
			? settings.Range : new Vector2( settings.Range.x, settings.Range.x + 1f );
		f.FalloffExponent = 1f;
		f.MaximumOpacity = 1f;
		f.ColorSource = FogColorSource.Constant;
		f.Color = settings.Color;
		f.SunLightingEnabled = false;
		f.SkyAffect = 0f;
		f.Enabled = enabled;
		return f;
	}

	void BuildFog( UnrealBspModel bsp, List<UnrealZoneFog> zones )
	{
		var settings = BuildZoneLookup( bsp, zones ).ToDictionary( entry => entry.Key, entry => FogSettings( entry.Value, entry.Key ) );
		if ( !settings.Values.Any( s => s.Enabled || s.ClearToFogColor ) ) return;

		// Only leaf zones can be returned by the controller. Missing entries inherit zone zero.
		var fallback = settings.GetValueOrDefault( (byte)0 ) ?? new UeFogZone();
		var leaves = new HashSet<byte>();
		if ( bsp != null )
		{
			foreach ( var node in bsp.Nodes )
			{
				if ( node.Back < 0 ) leaves.Add( node.Zone0 );
				if ( node.Front < 0 ) leaves.Add( node.Zone1 );
			}
		}
		if ( leaves.Count == 0 ) leaves.Add( 0 );
		var leafSettings = leaves.Select( zone => settings.GetValueOrDefault( zone ) ?? fallback ).ToArray();
		var first = leafSettings[0];
		bool uniform = leafSettings.All( s => s.Enabled == first.Enabled && s.ClearToFogColor == first.ClearToFogColor
			&& s.Color == first.Color && s.Range == first.Range );
		if ( uniform && !first.Enabled && !first.ClearToFogColor ) return;

		var go = new GameObject( true, "DistanceFog" ) { IsStatic = true };
		var fog = CreateFogComponent( go, uniform ? first : fallback, enabled: true );
		if ( uniform && !first.ClearToFogColor ) return;

		var controller = go.AddComponent<UeZoneFogController>( false );
		controller.Fog = fog;
		controller.Zones = settings.Values.ToList();
		controller.Nodes = uniform ? new List<UeFogBspNode>() : PruneFogBspNodes( bsp.Nodes );
		controller.Enabled = true;
	}

	/// <summary>
	/// Collapses BSP subtrees whose leaves all share one zone number so only zone-classifying
	/// planes are serialized into the scene, preserving exact ZoneAt(pos) results.
	/// </summary>
	internal static List<UeFogBspNode> PruneFogBspNodes( BspNode[] nodes )
	{
		if ( nodes == null || nodes.Length == 0 ) return new();

		var uniformZone = new int[nodes.Length];
		Array.Fill( uniformZone, -2 );
		var visitState = new byte[nodes.Length]; // 0 = unvisited, 1 = visiting, 2 = done
		var postOrder = new Stack<(int Index, bool Expanded)>();
		postOrder.Push( (0, false) );

		while ( postOrder.Count > 0 )
		{
			var (idx, expanded) = postOrder.Pop();
			if ( idx < 0 || idx >= nodes.Length ) continue;

			if ( !expanded )
			{
				if ( visitState[idx] != 0 ) continue;
				visitState[idx] = 1;
				postOrder.Push( (idx, true) );
				var n = nodes[idx];
				if ( n.Back >= 0 && n.Back < nodes.Length && visitState[n.Back] == 0 )
					postOrder.Push( (n.Back, false) );
				if ( n.Front >= 0 && n.Front < nodes.Length && visitState[n.Front] == 0 )
					postOrder.Push( (n.Front, false) );
			}
			else
			{
				var n = nodes[idx];
				int backZone = n.Back < 0 || n.Back >= nodes.Length
					? n.Zone0
					: (visitState[n.Back] == 2 ? uniformZone[n.Back] : -1);
				int frontZone = n.Front < 0 || n.Front >= nodes.Length
					? n.Zone1
					: (visitState[n.Front] == 2 ? uniformZone[n.Front] : -1);
				uniformZone[idx] = backZone >= 0 && backZone == frontZone ? backZone : -1;
				visitState[idx] = 2;
			}
		}

		// If the entire tree collapses to one zone, emit one trivial leaf node returning it.
		if ( uniformZone[0] >= 0 )
		{
			byte z = (byte)uniformZone[0];
			return [new UeFogBspNode { Plane = Vector4.Zero, Back = -1, Front = -1, BackZone = z, FrontZone = z }];
		}

		var oldToNew = new Dictionary<int, int>();
		var kept = new List<int>();
		var queue = new Queue<int>();
		oldToNew[0] = 0;
		kept.Add( 0 );
		queue.Enqueue( 0 );

		while ( queue.Count > 0 )
		{
			int idx = queue.Dequeue();
			var n = nodes[idx];
			if ( n.Back >= 0 && n.Back < nodes.Length && uniformZone[n.Back] < 0 && !oldToNew.ContainsKey( n.Back ) )
			{
				oldToNew[n.Back] = kept.Count;
				kept.Add( n.Back );
				queue.Enqueue( n.Back );
			}
			if ( n.Front >= 0 && n.Front < nodes.Length && uniformZone[n.Front] < 0 && !oldToNew.ContainsKey( n.Front ) )
			{
				oldToNew[n.Front] = kept.Count;
				kept.Add( n.Front );
				queue.Enqueue( n.Front );
			}
		}

		var result = new List<UeFogBspNode>( kept.Count );
		foreach ( int idx in kept )
		{
			var n = nodes[idx];
			int back = -1;
			byte backZone = n.Zone0;
			if ( n.Back >= 0 && n.Back < nodes.Length )
			{
				if ( uniformZone[n.Back] >= 0 )
					backZone = (byte)uniformZone[n.Back];
				else if ( oldToNew.TryGetValue( n.Back, out int mapped ) )
					back = mapped;
			}

			int front = -1;
			byte frontZone = n.Zone1;
			if ( n.Front >= 0 && n.Front < nodes.Length )
			{
				if ( uniformZone[n.Front] >= 0 )
					frontZone = (byte)uniformZone[n.Front];
				else if ( oldToNew.TryGetValue( n.Front, out int mapped ) )
					front = mapped;
			}

			result.Add( new UeFogBspNode
			{
				Plane = new Vector4( n.Plane.X, -n.Plane.Y, n.Plane.Z, n.Plane.W * UnrealMath.UnitScale ),
				Back = back,
				Front = front,
				BackZone = backZone,
				FrontZone = frontZone
			} );
		}
		return result;
	}

	/// <summary>
	/// UE2 draws the sky zone with the SkyZoneInfo's own fog. A sky zone without distance fog
	/// renders clear, so the skybox gets an explicit fog-suppressing override instead of inheriting
	/// the main zone's fog (which turned KF-Farm's sky solid black at its 1650-unit fog end).
	/// </summary>
	static Fog CreateClearSkyFog( GameObject owner )
	{
		var f = owner.AddComponent<Fog>( false );
		f.FogEnabled = false;
		f.Enabled = false;
		return f;
	}

	void BuildSkybox3D( UnrealPackage pkg, UnrealLevelData level )
	{
		var sky = level.SkyZone;
		if ( sky == null )
			return;

		string skyPath = $"mount://{Host.Ident}/maps/{_mapName.ToLowerInvariant()}_skybox{Host.MapExtension}.scene";
		SceneFile skyScene;
		Host.SetPendingSkyboxLevel( _mapName, pkg, level );
		try
		{
			skyScene = SceneFile.Load( skyPath );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Skipping skybox for {_mapName}: {ex.Message}" );
			return;
		}
		finally
		{
			Host.ClearPendingSkyboxLevel( _mapName );
		}
		if ( skyScene == null )
			return;

		// UE2 SkyZoneInfo is rotation-only (zero translation parallax) and evaluates its skybox
		// fog in unscaled skybox-room units. Anchor Skybox3D at scale 1 to the camera via UeSkyAnchor.
		var start = level.PlayerStarts.FirstOrDefault( ps => ps.Enabled );
		Vector3 initialPos = start != null ? UnrealMath.ToPosition( start.Location ) : Vector3.Zero;
		var go = new GameObject( true, "Skybox3D" )
		{
			LocalPosition = initialPos,
			LocalRotation = Rotation.Identity,
			LocalScale = Vector3.One
		};

		go.AddComponent<UeSkyAnchor>();
		var comp = go.AddComponent<Skybox3D>( false );
		comp.SkyboxScene = skyScene;
		comp.FogOverride = sky.Fog != null && sky.Fog.HasDistanceFog && sky.Fog.FogEnd > sky.Fog.FogStart
			? CreateFogComponent( go, FogSettings( sky.Fog, 0 ), enabled: false )
			: CreateClearSkyFog( go );
		comp.Enabled = true;
	}
}
