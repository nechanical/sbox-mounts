namespace UnrealEngine2;

/// <summary>
/// Render state a placement layers over an Unreal material: a BSP surface's PolyFlags, or an actor's bUnlit,
/// AmbientGlow, and static baked vertex lighting.
/// </summary>
public readonly record struct MaterialOverrides( bool TwoSided = false, bool Masked = false, bool Translucent = false, bool Unlit = false, float AmbientGlow = 0f, bool VertexLighting = false, bool Modulated = false )
{
	// An actor stores AmbientGlow as a byte, so placements that round to the same value share one material.
	int Glow => (int)MathF.Round( Math.Clamp( AmbientGlow, 0f, 1f ) * 255f );

	internal bool IsDefault => !TwoSided && !Masked && !Translucent && !Unlit && !VertexLighting && !Modulated && Glow == 0;
	internal string Variant => $"{(TwoSided ? 1 : 0)}{(Masked ? 1 : 0)}{(Translucent ? 1 : 0)}{(Unlit ? 1 : 0)}{(VertexLighting ? 1 : 0)}_{Glow}{(Modulated ? "_modulated" : "")}";
	internal MaterialOverrides Quantized => this with { AmbientGlow = Glow / 255f };
}
