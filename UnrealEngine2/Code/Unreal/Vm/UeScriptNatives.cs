using System;
using System.Collections.Generic;
using NumVec3 = System.Numerics.Vector3;

namespace UnrealEngine2.Unreal.Vm;

/// <summary>
/// Core UE2 / KF1 v128 native operators, math/string/vector/rotator functions,
/// state/latent primitives, actor lifecycle natives, and iterators.
/// </summary>
internal static class UeScriptNatives
{
	const int MaxStringLength = 8192;

	static string CapString( string s ) => s.Length <= MaxStringLength ? s : throw new UeScriptException( "string size limit exceeded" );

	static string Concat( UeScriptVm vm, string left, string right, bool spaced )
	{
		long length = (long)left.Length + right.Length + (spaced ? 1 : 0);
		if ( length > MaxStringLength ) throw new UeScriptException( "string size limit exceeded" );
		vm.ChargeWork( (int)length );
		return spaced ? left + " " + right : left + right;
	}

	static UeSlot[] EvalArgs( UeFrame f, UeExpr[] exprs )
	{
		if ( exprs.Length == 0 ) return [];
		var savedRecv = f.Receiver;
		var savedClass = f.ClassContext;
		f.Receiver = f.Self;
		f.ClassContext = null;
		var slots = new UeSlot[exprs.Length];
		try
		{
			for ( int i = 0; i < exprs.Length; i++ )
				slots[i] = exprs[i]( f );
		}
		finally
		{
			f.Receiver = savedRecv;
			f.ClassContext = savedClass;
		}
		return slots;
	}

	public static UeSlot InvokeNative( UeFrame f, int op, UeExpr[] argExprs )
	{
		// Short-circuit boolean operators evaluate RHS lazily.
		if ( op == 130 && argExprs.Length >= 2 ) // &&
		{
			if ( !EvalSingle( f, argExprs[0] ).Value.AsBool() ) return new UeSlot( UeValue.False );
			return new UeSlot( UeValue.FromBool( EvalSingle( f, argExprs[1] ).Value.AsBool() ) );
		}
		if ( op == 132 && argExprs.Length >= 2 ) // ||
		{
			if ( EvalSingle( f, argExprs[0] ).Value.AsBool() ) return new UeSlot( UeValue.True );
			return new UeSlot( UeValue.FromBool( EvalSingle( f, argExprs[1] ).Value.AsBool() ) );
		}

		var target = f.Receiver ?? f.Self;
		var args = EvalArgs( f, argExprs );
		return InvokeEvaluated( f, target, op, args );
	}

	static UeSlot EvalSingle( UeFrame f, UeExpr expr )
	{
		var savedRecv = f.Receiver;
		var savedClass = f.ClassContext;
		f.Receiver = f.Self;
		f.ClassContext = null;
		try { return expr( f ); }
		finally { f.Receiver = savedRecv; f.ClassContext = savedClass; }
	}

	public static UeSlot InvokeEvaluated( UeFrame f, UeObject target, int op, UeSlot[] args )
	{
		UeValue A = args.Length > 0 ? args[0].Value : UeValue.Null;
		UeValue B = args.Length > 1 ? args[1].Value : UeValue.Null;
		UeValue C = args.Length > 2 ? args[2].Value : UeValue.Null;

		switch ( op )
		{
			// --- String operators & functions ---
			case 112: return new( UeValue.FromString( Concat( f.Vm, A.AsString(), B.AsString(), false ) ) ); // $
			case 168: return new( UeValue.FromString( Concat( f.Vm, A.AsString(), B.AsString(), true ) ) ); // @
			case 115: return new( UeValue.FromBool( string.CompareOrdinal( A.AsString(), B.AsString() ) < 0 ) );
			case 116: return new( UeValue.FromBool( string.CompareOrdinal( A.AsString(), B.AsString() ) > 0 ) );
			case 120: return new( UeValue.FromBool( string.CompareOrdinal( A.AsString(), B.AsString() ) <= 0 ) );
			case 121: return new( UeValue.FromBool( string.CompareOrdinal( A.AsString(), B.AsString() ) >= 0 ) );
			case 122: return new( UeValue.FromBool( string.Equals( A.AsString(), B.AsString(), StringComparison.Ordinal ) ) );
			case 123: return new( UeValue.FromBool( !string.Equals( A.AsString(), B.AsString(), StringComparison.Ordinal ) ) );
			case 124: return new( UeValue.FromBool( string.Equals( A.AsString(), B.AsString(), StringComparison.OrdinalIgnoreCase ) ) ); // ~=
			case 125: return new( UeValue.FromInt( A.AsString().Length ) ); // Len
			case 126: return new( UeValue.FromInt( A.AsString().IndexOf( B.AsString(), StringComparison.Ordinal ) ) ); // InStr
			case 127: // Mid(s, i, [n])
			{
				string s = A.AsString();
				int start = Math.Clamp( B.AsInt(), 0, s.Length );
				int len = args.Length >= 3 && !C.IsNone ? Math.Clamp( C.AsInt(), 0, s.Length - start ) : s.Length - start;
				return new( UeValue.FromString( s.Substring( start, len ) ) );
			}
			case 128: // Left(s, i)
			{
				string s = A.AsString();
				return new( UeValue.FromString( s[..Math.Clamp( B.AsInt(), 0, s.Length )] ) );
			}
			case 201: // Repl(src, match, with, [caseSensitive])
			{
				string src = A.AsString(), match = B.AsString(), with = C.AsString();
				if ( string.IsNullOrEmpty( match ) ) return new( UeValue.FromString( src ) );
				bool cs = args.Length >= 4 && args[3].Value.AsBool();
				var comparison = cs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
				f.Vm.ChargeWork( src.Length );
				long length = src.Length;
				for ( int i = src.IndexOf( match, comparison ); i >= 0; i = src.IndexOf( match, i + match.Length, comparison ) )
				{
					length += with.Length - match.Length;
					if ( with.Length > match.Length && length > MaxStringLength ) throw new UeScriptException( "string size limit exceeded" );
				}
				if ( length > MaxStringLength ) throw new UeScriptException( "string size limit exceeded" );
				f.Vm.ChargeWork( (int)length );
				return new( UeValue.FromString( src.Replace( match, with, comparison ) ) );
			}
			case 234: // Right(s, i)
			{
				string s = A.AsString();
				int n = Math.Clamp( B.AsInt(), 0, s.Length );
				return new( UeValue.FromString( s[(s.Length - n)..] ) );
			}
			case 235: return new( UeValue.FromString( A.AsString().ToUpperInvariant() ) ); // Caps
			case 236: return new( UeValue.FromString( ((char)A.AsInt()).ToString() ) ); // Chr
			case 237: { string s = A.AsString(); return new( UeValue.FromInt( s.Length > 0 ? s[0] : 0 ) ); } // Asc
			case 238: return new( UeValue.FromString( A.AsString().ToLowerInvariant() ) ); // Locs
			case 239: // Divide(src, divider, out left, out right)
			{
				string src = A.AsString(), div = B.AsString();
				int idx = string.IsNullOrEmpty( div ) ? -1 : src.IndexOf( div, StringComparison.Ordinal );
				if ( idx < 0 ) return new( UeValue.False );
				if ( args.Length > 2 ) args[2].Write( UeValue.FromString( src[..idx] ) );
				if ( args.Length > 3 ) args[3].Write( UeValue.FromString( src[(idx + div.Length)..] ) );
				return new( UeValue.True );
			}
			case 322: return new( args[0].Write( UeValue.FromString( Concat( f.Vm, A.AsString(), B.AsString(), false ) ) ) ); // $=
			case 323: return new( args[0].Write( UeValue.FromString( Concat( f.Vm, A.AsString(), B.AsString(), true ) ) ) ); // @=
			case 324: // -= (remove substring)
			{
				string sub = B.AsString();
				string res = string.IsNullOrEmpty( sub ) ? A.AsString() : A.AsString().Replace( sub, "", StringComparison.Ordinal );
				return new( args[0].Write( UeValue.FromString( res ) ) );
			}

			// --- Object / Class / Name equality ---
			case 114: case 254: return new( UeValue.FromBool( A.EqualsUe( B ) ) );
			case 119: case 255: return new( UeValue.FromBool( !A.EqualsUe( B ) ) );

			// --- Bool operators ---
			case 129: return new( UeValue.FromBool( !A.AsBool() ) ); // !
			case 131: return new( UeValue.FromBool( A.AsBool() ^ B.AsBool() ) ); // ^^
			case 242: return new( UeValue.FromBool( A.AsBool() == B.AsBool() ) );
			case 243: return new( UeValue.FromBool( A.AsBool() != B.AsBool() ) );

			// --- Byte compound operators ---
			case 133: return new( args[0].Write( UeValue.FromByte( (byte)(A.AsByte() * B.AsByte()) ) ) );
			case 134: return new( args[0].Write( UeValue.FromByte( B.AsByte() == 0 ? (byte)0 : (byte)(A.AsByte() / B.AsByte()) ) ) );
			case 135: return new( args[0].Write( UeValue.FromByte( (byte)(A.AsByte() + B.AsByte()) ) ) );
			case 136: return new( args[0].Write( UeValue.FromByte( (byte)(A.AsByte() - B.AsByte()) ) ) );
			case 137: return new( args[0].Write( UeValue.FromByte( (byte)(A.AsByte() + 1) ) ) );
			case 138: return new( args[0].Write( UeValue.FromByte( (byte)(A.AsByte() - 1) ) ) );
			case 139: { byte prev = A.AsByte(); args[0].Write( UeValue.FromByte( (byte)(prev + 1) ) ); return new( UeValue.FromByte( prev ) ); }
			case 140: { byte prev = A.AsByte(); args[0].Write( UeValue.FromByte( (byte)(prev - 1) ) ); return new( UeValue.FromByte( prev ) ); }

			// --- Int operators & functions ---
			case 141: return new( UeValue.FromInt( ~A.AsInt() ) );
			case 143: return new( UeValue.FromInt( -A.AsInt() ) );
			case 144: return new( UeValue.FromInt( A.AsInt() * B.AsInt() ) );
			case 145: { int d = B.AsInt(); return new( UeValue.FromInt( d == 0 ? 0 : (int)((long)A.AsInt() / d) ) ); }
			case 146: return new( UeValue.FromInt( A.AsInt() + B.AsInt() ) );
			case 147: return new( UeValue.FromInt( A.AsInt() - B.AsInt() ) );
			case 148: return new( UeValue.FromInt( A.AsInt() << B.AsInt() ) );
			case 149: return new( UeValue.FromInt( A.AsInt() >> B.AsInt() ) );
			case 196: return new( UeValue.FromInt( (int)((uint)A.AsInt() >> B.AsInt()) ) );
			case 150: return new( UeValue.FromBool( A.AsInt() < B.AsInt() ) );
			case 151: return new( UeValue.FromBool( A.AsInt() > B.AsInt() ) );
			case 152: return new( UeValue.FromBool( A.AsInt() <= B.AsInt() ) );
			case 153: return new( UeValue.FromBool( A.AsInt() >= B.AsInt() ) );
			case 154: return new( UeValue.FromBool( A.AsInt() == B.AsInt() ) );
			case 155: return new( UeValue.FromBool( A.AsInt() != B.AsInt() ) );
			case 156: return new( UeValue.FromInt( A.AsInt() & B.AsInt() ) );
			case 157: return new( UeValue.FromInt( A.AsInt() ^ B.AsInt() ) );
			case 158: return new( UeValue.FromInt( A.AsInt() | B.AsInt() ) );
			case 159: return new( args[0].Write( UeValue.FromInt( (int)(A.AsInt() * B.AsFloat()) ) ) );
			case 160: { float d = B.AsFloat(); return new( args[0].Write( UeValue.FromInt( d == 0f ? 0 : (int)(A.AsInt() / d) ) ) ); }
			case 161: return new( args[0].Write( UeValue.FromInt( A.AsInt() + B.AsInt() ) ) );
			case 162: return new( args[0].Write( UeValue.FromInt( A.AsInt() - B.AsInt() ) ) );
			case 163: return new( args[0].Write( UeValue.FromInt( A.AsInt() + 1 ) ) );
			case 164: return new( args[0].Write( UeValue.FromInt( A.AsInt() - 1 ) ) );
			case 165: { int prev = A.AsInt(); args[0].Write( UeValue.FromInt( prev + 1 ) ); return new( UeValue.FromInt( prev ) ); }
			case 166: { int prev = A.AsInt(); args[0].Write( UeValue.FromInt( prev - 1 ) ); return new( UeValue.FromInt( prev ) ); }
			case 167: { int max = A.AsInt(); return new( UeValue.FromInt( max <= 0 ? 0 : f.Vm.Rng.Next( max ) ) ); } // Rand
			case 249: return new( UeValue.FromInt( Math.Min( A.AsInt(), B.AsInt() ) ) );
			case 250: return new( UeValue.FromInt( Math.Max( A.AsInt(), B.AsInt() ) ) );
			case 251: return new( UeValue.FromInt( Math.Clamp( A.AsInt(), B.AsInt(), C.AsInt() ) ) );

			// --- Float operators & math ---
			case 169: return new( UeValue.FromFloat( -A.AsFloat() ) );
			case 170: return new( UeValue.FromFloat( MathF.Pow( A.AsFloat(), B.AsFloat() ) ) );
			case 171: return new( UeValue.FromFloat( A.AsFloat() * B.AsFloat() ) );
			case 172: { float d = B.AsFloat(); return new( UeValue.FromFloat( d == 0f ? 0f : A.AsFloat() / d ) ); }
			case 173: { float d = B.AsFloat(); return new( UeValue.FromFloat( d == 0f ? 0f : A.AsFloat() % d ) ); }
			case 174: return new( UeValue.FromFloat( A.AsFloat() + B.AsFloat() ) );
			case 175: return new( UeValue.FromFloat( A.AsFloat() - B.AsFloat() ) );
			case 176: return new( UeValue.FromBool( A.AsFloat() < B.AsFloat() ) );
			case 177: return new( UeValue.FromBool( A.AsFloat() > B.AsFloat() ) );
			case 178: return new( UeValue.FromBool( A.AsFloat() <= B.AsFloat() ) );
			case 179: return new( UeValue.FromBool( A.AsFloat() >= B.AsFloat() ) );
			case 180: return new( UeValue.FromBool( A.AsFloat() == B.AsFloat() ) );
			case 181: return new( UeValue.FromBool( A.AsFloat() != B.AsFloat() ) );
			case 210: return new( UeValue.FromBool( MathF.Abs( A.AsFloat() - B.AsFloat() ) < 0.0001f ) ); // ~=
			case 182: return new( args[0].Write( UeValue.FromFloat( A.AsFloat() * B.AsFloat() ) ) );
			case 183: { float d = B.AsFloat(); return new( args[0].Write( UeValue.FromFloat( d == 0f ? 0f : A.AsFloat() / d ) ) ); }
			case 184: return new( args[0].Write( UeValue.FromFloat( A.AsFloat() + B.AsFloat() ) ) );
			case 185: return new( args[0].Write( UeValue.FromFloat( A.AsFloat() - B.AsFloat() ) ) );
			case 186: return new( UeValue.FromFloat( MathF.Abs( A.AsFloat() ) ) );
			case 187: return new( UeValue.FromFloat( MathF.Sin( A.AsFloat() ) ) );
			case 188: return new( UeValue.FromFloat( MathF.Cos( A.AsFloat() ) ) );
			case 189: return new( UeValue.FromFloat( MathF.Tan( A.AsFloat() ) ) );
			case 190: return new( UeValue.FromFloat( args.Length >= 2 ? MathF.Atan2( A.AsFloat(), B.AsFloat() ) : MathF.Atan( A.AsFloat() ) ) );
			case 191: return new( UeValue.FromFloat( MathF.Exp( A.AsFloat() ) ) );
			case 192: return new( UeValue.FromFloat( MathF.Log( MathF.Max( 1e-12f, A.AsFloat() ) ) ) );
			case 193: return new( UeValue.FromFloat( MathF.Sqrt( MathF.Max( 0f, A.AsFloat() ) ) ) );
			case 194: { float v = A.AsFloat(); return new( UeValue.FromFloat( v * v ) ); }
			case 195: return new( UeValue.FromFloat( (float)f.Vm.Rng.NextDouble() ) ); // FRand
			case 244: return new( UeValue.FromFloat( MathF.Min( A.AsFloat(), B.AsFloat() ) ) );
			case 245: return new( UeValue.FromFloat( MathF.Max( A.AsFloat(), B.AsFloat() ) ) );
			case 246: return new( UeValue.FromFloat( Math.Clamp( A.AsFloat(), B.AsFloat(), C.AsFloat() ) ) );
			case 247: { float alpha = A.AsFloat(), lo = B.AsFloat(), hi = C.AsFloat(); return new( UeValue.FromFloat( lo + alpha * (hi - lo) ) ); } // Lerp
			case 248: { float alpha = A.AsFloat(), lo = B.AsFloat(), hi = C.AsFloat(); float t = alpha * alpha * (3f - 2f * alpha); return new( UeValue.FromFloat( lo + t * (hi - lo) ) ); } // Smerp

			// --- Vector operators & functions ---
			case 211: return new( UeValue.FromVector( -A.AsVector() ) );
			case 212: return new( UeValue.FromVector( A.AsVector() * B.AsFloat() ) );
			case 213: return new( UeValue.FromVector( B.AsVector() * A.AsFloat() ) );
			case 214: { float d = B.AsFloat(); return new( UeValue.FromVector( d == 0f ? NumVec3.Zero : A.AsVector() / d ) ); }
			case 215: return new( UeValue.FromVector( A.AsVector() + B.AsVector() ) );
			case 216: return new( UeValue.FromVector( A.AsVector() - B.AsVector() ) );
			case 217: return new( UeValue.FromBool( A.AsVector() == B.AsVector() ) );
			case 218: return new( UeValue.FromBool( A.AsVector() != B.AsVector() ) );
			case 219: return new( UeValue.FromFloat( NumVec3.Dot( A.AsVector(), B.AsVector() ) ) );
			case 220: return new( UeValue.FromVector( NumVec3.Cross( A.AsVector(), B.AsVector() ) ) );
			case 221: return new( args[0].Write( UeValue.FromVector( A.AsVector() * B.AsFloat() ) ) );
			case 222: { float d = B.AsFloat(); return new( args[0].Write( UeValue.FromVector( d == 0f ? NumVec3.Zero : A.AsVector() / d ) ) ); }
			case 223: return new( args[0].Write( UeValue.FromVector( A.AsVector() + B.AsVector() ) ) );
			case 224: return new( args[0].Write( UeValue.FromVector( A.AsVector() - B.AsVector() ) ) );
			case 225: return new( UeValue.FromFloat( A.AsVector().Length() ) ); // VSize
			case 226: { var v = A.AsVector(); float len = v.Length(); return new( UeValue.FromVector( len > 1e-6f ? v / len : NumVec3.Zero ) ); } // Normal
			case 229: // GetAxes(rot, out X, out Y, out Z)
			{
				A.AsRotator().GetAxes( out var vx, out var vy, out var vz );
				if ( args.Length > 1 ) args[1].Write( UeValue.FromVector( vx ) );
				if ( args.Length > 2 ) args[2].Write( UeValue.FromVector( vy ) );
				if ( args.Length > 3 ) args[3].Write( UeValue.FromVector( vz ) );
				return default;
			}
			case 252: // VRand
			{
				float x = (float)(f.Vm.Rng.NextDouble() * 2.0 - 1.0);
				float y = (float)(f.Vm.Rng.NextDouble() * 2.0 - 1.0);
				float z = (float)(f.Vm.Rng.NextDouble() * 2.0 - 1.0);
				var v = new NumVec3( x, y, z );
				float len = v.Length();
				return new( UeValue.FromVector( len > 1e-6f ? v / len : NumVec3.UnitX ) );
			}
			case 275: // vector << rotator
			{
				var v = A.AsVector();
				B.AsRotator().GetAxes( out var vx, out var vy, out var vz );
				return new( UeValue.FromVector( vx * v.X + vy * v.Y + vz * v.Z ) );
			}
			case 276: // vector >> rotator
			{
				var v = A.AsVector();
				B.AsRotator().GetAxes( out var vx, out var vy, out var vz );
				return new( UeValue.FromVector( new NumVec3( NumVec3.Dot( v, vx ), NumVec3.Dot( v, vy ), NumVec3.Dot( v, vz ) ) ) );
			}
			case 296: return new( UeValue.FromVector( A.AsVector() * B.AsVector() ) );
			case 297: return new( args[0].Write( UeValue.FromVector( A.AsVector() * B.AsVector() ) ) );
			case 300: { var v = A.AsVector(); var n = B.AsVector(); return new( UeValue.FromVector( v - 2f * NumVec3.Dot( v, n ) * n ) ); }

			// --- Rotator operators ---
			case 142: return new( UeValue.FromBool( A.AsRotator() == B.AsRotator() ) );
			case 203: return new( UeValue.FromBool( A.AsRotator() != B.AsRotator() ) );
			case 287: { var r = A.AsRotator(); float s = B.AsFloat(); return new( UeValue.FromRotator( new( (int)(r.Pitch * s), (int)(r.Yaw * s), (int)(r.Roll * s) ) ) ); }
			case 288: { float s = A.AsFloat(); var r = B.AsRotator(); return new( UeValue.FromRotator( new( (int)(r.Pitch * s), (int)(r.Yaw * s), (int)(r.Roll * s) ) ) ); }
			case 289: { var r = A.AsRotator(); float s = B.AsFloat(); return new( UeValue.FromRotator( s == 0f ? UeRotator.Zero : new( (int)(r.Pitch / s), (int)(r.Yaw / s), (int)(r.Roll / s) ) ) ); }
			case 290: { var r = A.AsRotator(); float s = B.AsFloat(); return new( args[0].Write( UeValue.FromRotator( new( (int)(r.Pitch * s), (int)(r.Yaw * s), (int)(r.Roll * s) ) ) ) ); }
			case 291: { var r = A.AsRotator(); float s = B.AsFloat(); return new( args[0].Write( UeValue.FromRotator( s == 0f ? UeRotator.Zero : new( (int)(r.Pitch / s), (int)(r.Yaw / s), (int)(r.Roll / s) ) ) ) ); }
			case 316: { var r1 = A.AsRotator(); var r2 = B.AsRotator(); return new( UeValue.FromRotator( new( r1.Pitch + r2.Pitch, r1.Yaw + r2.Yaw, r1.Roll + r2.Roll ) ) ); }
			case 317: { var r1 = A.AsRotator(); var r2 = B.AsRotator(); return new( UeValue.FromRotator( new( r1.Pitch - r2.Pitch, r1.Yaw - r2.Yaw, r1.Roll - r2.Roll ) ) ); }
			case 318: { var r1 = A.AsRotator(); var r2 = B.AsRotator(); return new( args[0].Write( UeValue.FromRotator( new( r1.Pitch + r2.Pitch, r1.Yaw + r2.Yaw, r1.Roll + r2.Roll ) ) ) ); }
			case 319: { var r1 = A.AsRotator(); var r2 = B.AsRotator(); return new( args[0].Write( UeValue.FromRotator( new( r1.Pitch - r2.Pitch, r1.Yaw - r2.Yaw, r1.Roll - r2.Roll ) ) ) ); }
			case 320: return new( UeValue.FromRotator( A.AsRotator().Normalized() ) );

			// --- Reflection / Logging / State / Latent ---
			case 113: // GotoState([stateName], [label])
			{
				string state = args.Length > 0 && !A.IsNone ? A.AsName() : "";
				string label = args.Length > 1 && !B.IsNone ? B.AsName() : "Begin";
				f.Vm.GotoState( target, state, label );
				return default;
			}
			case 117: // Enable(probeName)
				target?.DisabledProbes.Remove( A.AsName() );
				return default;
			case 118: // Disable(probeName)
				target?.DisabledProbes.Add( A.AsName() );
				return default;
			case 231: // Log(s, [tag])
				f.Vm.EmitLog( A.AsString(), args.Length > 1 ? B.AsName() : target?.Class?.ObjectName ?? "ScriptLog" );
				return default;
			case 232: // Warn(s)
				f.Vm.EmitLog( "WARN: " + A.AsString(), target?.Class?.ObjectName ?? "ScriptWarning" );
				return default;
			case 233: // Error(s)
				throw new UeScriptException( "Script Error: " + A.AsString() );
			case 256: // Sleep(seconds)
				if ( target != null ) target.LatentSleepRemaining = MathF.Max( 0.0001f, A.AsFloat() );
				return default;
			case 258: // ClassIsChildOf(testClass, parentClass)
				return new( UeValue.FromBool( A.AsClass != null && B.AsClass != null && A.AsClass.IsChildOf( B.AsClass ) ) );
			case 261: // FinishAnim([channel])
				if ( target != null ) target.WaitingForAnim = true;
				return default;
			case 281: // IsInState(stateName)
				return new( UeValue.FromBool( target != null && target.StateName.Equals( A.AsName(), StringComparison.OrdinalIgnoreCase ) ) );
			case 284: // GetStateName()
				return new( UeValue.FromName( string.IsNullOrEmpty( target?.StateName ) ? "None" : target.StateName ) );
			case 303: // IsA(className)
				return new( UeValue.FromBool( target != null && target.IsA( A.AsName() ) ) );

			// --- Actor lifecycle & world natives ---
			case 262: // SetCollision([bNewColActors], [bNewBlockActors])
				if ( target != null )
				{
					if ( args.Length > 0 && !A.IsNone ) target.SetField( "bCollideActors", UeValue.FromBool( A.AsBool() ) );
					if ( args.Length > 1 && !B.IsNone ) target.SetField( "bBlockActors", UeValue.FromBool( B.AsBool() ) );
				}
				return default;
			case 264: // PlaySound(sound, [slot], [volume], [bNoOverride], [radius], [pitch], [bAttenuate])
				f.Vm.HostCallback( "PlaySound", target, args );
				return default;
			case 267: // SetLocation(newLocation)
				if ( target != null ) target.SetField( "Location", UeValue.FromVector( A.AsVector() ) );
				f.Vm.HostCallback( "SetLocation", target, args );
				return new( UeValue.True );
			case 278: // Spawn(class, [owner], [tag], [location], [rotation])
			{
				var cls = A.AsClass;
				if ( cls == null ) return new( UeValue.Null );
				var owner = args.Length > 1 ? B.AsObject : null;
				string tag = args.Length > 2 && !C.IsNone ? C.AsName() : null;
				NumVec3? loc = args.Length > 3 && !args[3].Value.IsNone ? args[3].Value.AsVector() : null;
				UeRotator? rot = args.Length > 4 && !args[4].Value.IsNone ? args[4].Value.AsRotator() : null;
				var spawned = f.Vm.SpawnActor( cls, owner, tag, loc, rot );
				return new( UeValue.FromObject( spawned ) );
			}
			case 279: // Destroy()
				return new( UeValue.FromBool( f.Vm.DestroyActor( target ) ) );
			case 280: // SetTimer(rate, bLoop)
				if ( target != null )
				{
					float rate = A.AsFloat();
					bool loop = args.Length > 1 && B.AsBool();
					target.TimerRate = rate > 0f ? rate : 0f;
					target.TimerRemaining = target.TimerRate;
					target.TimerLoop = loop;
					f.Vm.HostCallback( "SetTimer", target, args );
				}
				return default;
			case 283: // SetCollisionSize(radius, height)
				if ( target != null )
				{
					target.SetField( "CollisionRadius", UeValue.FromFloat( A.AsFloat() ) );
					target.SetField( "CollisionHeight", UeValue.FromFloat( B.AsFloat() ) );
				}
				return new( UeValue.True );
			case 299: // SetRotation(newRotation)
				if ( target != null ) target.SetField( "Rotation", UeValue.FromRotator( A.AsRotator() ) );
				f.Vm.HostCallback( "SetRotation", target, args );
				return new( UeValue.True );

			// --- Actor Iterators ---
			case 304: // AllActors(baseClass, out actor, [matchTag])
			case 313: // DynamicActors(baseClass, out actor, [matchTag])
			{
				var baseCls = A.AsClass;
				string matchTag = args.Length > 2 && !C.IsNone ? C.AsName() : null;
				var matches = f.Vm.FindActors( baseCls, matchTag, dynamicOnly: op == 313 );
				if ( args.Length > 1 )
					f.PendingIterator = new UeIteratorState { Items = matches, TargetSlot = args[1] };
				return default;
			}
			case 305: // ChildActors(baseClass, out actor)
			{
				var baseCls = A.AsClass;
				var matches = f.Vm.FindActors( baseCls, null, ownerFilter: target );
				if ( args.Length > 1 )
					f.PendingIterator = new UeIteratorState { Items = matches, TargetSlot = args[1] };
				return default;
			}
			case 309: // RadiusActors(baseClass, out actor, radius, [loc])
			case 311: // VisibleActors
			case 312: // VisibleCollidingActors
			{
				var baseCls = A.AsClass;
				float radius = args.Length > 2 ? C.AsFloat() : 0f;
				NumVec3 origin = args.Length > 3 && !args[3].Value.IsNone ? args[3].Value.AsVector() : (target?.GetField( "Location" ).AsVector() ?? NumVec3.Zero);
				var matches = f.Vm.FindActorsInRadius( baseCls, origin, radius );
				if ( args.Length > 1 )
					f.PendingIterator = new UeIteratorState { Items = matches, TargetSlot = args[1] };
				return default;
			}

			default:
				// Gracefully forward unknown natives to host callback if registered, otherwise return Null.
				return new( f.Vm.HostCallback( $"Native_{op}", target, args ) );
		}
	}

	/// <summary>
	/// Built-in implementations for common non-indexed engine/mutator/map methods when retail bytecode
	/// isn't loaded or needs to bridge to the s&amp;box host.
	/// </summary>
	public static bool TryInvokeBuiltinMethod( UeScriptVm vm, UeObject target, string name, UeSlot[] args, out UeValue result )
	{
		result = UeValue.Null;
		switch ( name.ToLowerInvariant() )
		{
			case "addtopackagemap":
			case "saveconfig":
			case "staticsaveconfig":
				return true;

			case "dynamicloadobject":
			{
				string path = args.Length > 0 ? args[0].Value.AsString() : "";
				var cls = vm.Loader.FindClass( path );
				result = cls != null ? UeValue.FromClass( cls ) : UeValue.FromString( path );
				return true;
			}

			case "triggerevent":
			{
				string eventName = args.Length > 0 ? args[0].Value.AsName() : "";
				var other = args.Length > 1 ? args[1].Value.AsObject : target;
				var instigator = args.Length > 2 ? args[2].Value.AsObject : null;
				vm.TriggerEvent( eventName, other, instigator );
				return true;
			}

			case "untriggerevent":
			{
				string eventName = args.Length > 0 ? args[0].Value.AsName() : "";
				var other = args.Length > 1 ? args[1].Value.AsObject : target;
				var instigator = args.Length > 2 ? args[2].Value.AsObject : null;
				vm.UnTriggerEvent( eventName, other, instigator );
				return true;
			}

			case "giveweapon":
			{
				string weaponClass = args.Length > 0 ? args[0].Value.AsString() : "";
				result = vm.HostCallback( "GiveWeapon", target, args );
				if ( !string.IsNullOrEmpty( weaponClass ) )
					vm.RecordGrantedWeapon( target, weaponClass );
				return true;
			}

			case "broadcastmessage":
			case "broadcast":
			case "clientmessage":
				result = vm.HostCallback( name, target, args );
				return true;

			case "addmutator":
			{
				string clsName = args.Length > 0 ? args[0].Value.AsString() : "";
				if ( !string.IsNullOrEmpty( clsName ) )
					vm.AddMutator( clsName );
				return true;
			}

			case "replacewith":
			{
				var other = args.Length > 0 ? args[0].Value.AsObject : null;
				string clsName = args.Length > 1 ? args[1].Value.AsString() : "";
				result = UeValue.FromBool( vm.ReplaceActor( other, clsName ) );
				return true;
			}

			case "getitemname":
			{
				string full = args.Length > 0 ? args[0].Value.AsString() : "";
				int dot = full.LastIndexOf( '.' );
				result = UeValue.FromString( dot >= 0 ? full[(dot + 1)..] : full );
				return true;
			}

			case "getpropertytext":
			{
				string propName = args.Length > 0 ? args[0].Value.AsString() : "";
				result = UeValue.FromString( target != null && !string.IsNullOrEmpty( propName ) ? target.GetField( propName ).AsString() : "" );
				return true;
			}

			case "setpropertytext":
			{
				string propName = args.Length > 0 ? args[0].Value.AsString() : "";
				string raw = args.Length > 1 ? args[1].Value.AsString() : "";
				if ( target != null && !string.IsNullOrEmpty( propName ) )
				{
					vm.ChargeWork( raw.Length + propName.Length );
					target.SetField( CapString( propName ), UeScriptPackageLoader.ParseConfigValue( CapString( raw ), target.GetField( propName ) ) );
				}
				return true;
			}

			case "alwayskeep":
			{
				var next = target?.GetField( "NextMutator" ).AsObject;
				result = next != null ? vm.Call( next, "AlwaysKeep", args ) : UeValue.False;
				return true;
			}

			case "checkrelevance":
			{
				var other = args.Length > 0 ? args[0].Value.AsObject : null;
				result = UeValue.FromBool( other != null && vm.RunCheckReplacement( other ) );
				return true;
			}

			case "isrelevant":
			{
				var other = args.Length > 0 ? args[0].Value.AsObject : null;
				bool keep = other != null && vm.RunCheckReplacement( other );
				result = UeValue.FromBool( keep );
				return true;
			}

			case "modifyplayer":
			{
				// Engine.Mutator.ModifyPlayer forwards to NextMutator if chained.
				var next = target?.GetField( "NextMutator" ).AsObject;
				if ( next != null )
					vm.Call( next, "ModifyPlayer", args );
				else
					vm.HostCallback( "NextMutator", target, args );
				return true;
			}

			case "checkreplacement":
				result = UeValue.True;
				return true;

			case "mutate":
			{
				var next = target?.GetField( "NextMutator" ).AsObject;
				if ( next != null ) vm.Call( next, "Mutate", args );
				return true;
			}

			case "proceedtosectionend":
				result = vm.HostCallback( "SectionEnd", target, args );
				return true;

			case "checkifnearplayer":
			case "getinstigator":
			case "setwalking":
			case "hurtradius":
			case "healdamage":
			case "clientplaysound":
				result = vm.HostCallback( name, target, args );
				return true;

			case "setphysics":
				if ( target != null && args.Length > 0 )
					target.SetField( "Physics", UeValue.FromByte( args[0].Value.AsByte() ) );
				result = vm.HostCallback( name, target, args );
				return true;

			case "split":
			{
				// Static/Object Split(src, delim, out array)
				string src = args.Length > 0 ? args[0].Value.AsString() : "";
				string delim = args.Length > 1 ? args[1].Value.AsString() : "";
				vm.ChargeWork( src.Length );
				var parts = string.IsNullOrEmpty( delim ) ? [src] : src.Split( delim, UeArray.MaxLength + 1, StringSplitOptions.None );
				if ( parts.Length > UeArray.MaxLength ) throw new UeScriptException( "String split exceeds array limit" );
				vm.ChargeWork( parts.Length );
				var arr = new UeArray( () => UeValue.FromString( "" ) );
				foreach ( var p in parts ) arr.Items.Add( UeValue.FromString( p ) );
				if ( args.Length > 2 ) args[2].Write( UeValue.FromArray( arr ) );
				result = UeValue.FromInt( arr.Count );
				return true;
			}

			default:
				return false;
		}
	}
}
