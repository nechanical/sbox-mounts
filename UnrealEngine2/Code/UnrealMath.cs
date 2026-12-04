using UnrealEngine2.Unreal;

namespace UnrealEngine2;

/// <summary>
/// Coordinate, rotation, and color conversions between Unreal Engine 2 (left-handed, Z-up, X-forward, Y-right)
/// and s&box / Source 2 (right-handed, Z-up, X-forward, Y-left).
/// </summary>
public static class UnrealMath
{
	/// <summary>
	/// UE2 (UT2004 / KF1) uses ~16 UU/ft (player ~92 UU tall); s&box uses 12 units/ft (player 72 units tall).
	/// </summary>
	public const float UnitScale = 0.75f;

	const float RotatorToRadians = (MathF.PI * 2f) / 65536f;
	const float RotatorToDegrees = 360f / 65536f;

	public static Vector3 ToPosition( UVec3 v )
		=> new( v.X * UnitScale, -v.Y * UnitScale, v.Z * UnitScale );

	public static Vector3 ToDirection( UVec3 v )
		=> new( v.X, -v.Y, v.Z );

	public static Vector3 ToScale( UVec3 v )
		=> new( v.X, v.Y, v.Z );

	/// <summary>
	/// Converts a UE2 FRotator (Pitch, Yaw, Roll in 0..65535) to an s&box Rotation by mirroring Y.
	/// </summary>
	public static Rotation ToRotation( URotator r )
	{
		float pitch = r.Pitch * RotatorToRadians;
		float yaw = r.Yaw * RotatorToRadians;
		float roll = r.Roll * RotatorToRadians;

		float sp = MathF.Sin( pitch );
		float cp = MathF.Cos( pitch );
		float sy = MathF.Sin( yaw );
		float cy = MathF.Cos( yaw );
		float sr = MathF.Sin( roll );
		float cr = MathF.Cos( roll );

		// UE2 FRotationMatrix basis (X=forward, Y=right, Z=up)
		var ux = new Vector3( cp * cy, cp * sy, sp );
		var uy = new Vector3( sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp );
		var uz = new Vector3( -(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp );

		// Mirror Y into s&box (Forward = +X, Up = +Z)
		var fwd = new Vector3( ux.x, -ux.y, ux.z ).Normal;
		var up = new Vector3( uz.x, -uz.y, uz.z ).Normal;

		return Rotation.LookAt( fwd, up );
	}

	/// <summary>
	/// Converts a UE2 FQuat into an s&box Rotation by conjugating with Y-mirror S = diag(1, -1, 1).
	/// </summary>
	public static Rotation ToRotation( UQuat q )
	{
		var rot = new Rotation( -q.X, q.Y, -q.Z, q.W );
		return rot.Normal;
	}

	/// <summary>
	/// Converts UE2 HSV light color (Hue 0..255, Saturation 0..255 where 255 = white/desaturated in UE2!) to linear RGB Color.
	/// </summary>
	public static Color FromUnrealHsv( byte hue, byte saturation, byte value = 255 )
	{
		float h = (hue / 255f) * 360f;
		// Note: In Unreal Engine 1/2, LightSaturation=0 is fully saturated and LightSaturation=255 is white!
		float s = 1f - (saturation / 255f);
		float v = value / 255f;

		float c = v * s;
		float x = c * (1f - MathF.Abs( (h / 60f) % 2f - 1f ));
		float m = v - c;

		float r, g, b;
		if ( h < 60f ) { r = c; g = x; b = 0f; }
		else if ( h < 120f ) { r = x; g = c; b = 0f; }
		else if ( h < 180f ) { r = 0f; g = c; b = x; }
		else if ( h < 240f ) { r = 0f; g = x; b = c; }
		else if ( h < 300f ) { r = x; g = 0f; b = c; }
		else { r = c; g = 0f; b = x; }

		return new Color( r + m, g + m, b + m, 1f );
	}

	public static Color FromUnrealColor( UColor c )
		=> new( c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f );
}
