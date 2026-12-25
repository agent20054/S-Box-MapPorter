// Written by MapPorter: how Source draws a prop. The light times the texture, and nothing else: a Source material shines only
// where its $envmap or $phong says so, and MapPorter writes that reflection into the glow texture. s&box's own shader adds a
// reflection of the surroundings to every material, which turns dark props grey.
import sbox.surface.v1;

[VertexLayout( VertexLayout.Standard ), ShaderFlag( "NeedsLightProbe" )]
public struct MapPorterProp : ISurface
{
	[Sampler( Filter.Trilinear, Address.Wrap )] SamplerState g_MapPorterTrilinear;

	[Group( "Translucent" ), Feature, AlphaTest] bool AlphaTest;
	[Group( "Translucent" ), Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Group( "Translucent" ), Feature, Blend( BlendMode.Additive )] bool AdditiveBlend;
	[Group( "PBR" ), Feature] bool SelfIllum;
	[Group( "Rendering" ), Feature, TwoSided] bool RenderBackfaces;

	[Opacity] Texture2D Color;
	[Group( "Color", 10, 20 ), Color] float3 ColorTint = float3( 1, 1, 1 );
	Texture2D Normal;
	[Group( "Translucent" ), Range( 0.01, 0.99 ), ShowIf( "AlphaTest != 0" )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "Translucent != 0" )] float OpacityScale = 1;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	[When( "SelfIllum" ), Srgb, Input( Inputs.SelfIllumMask, "Self Illum", 60, 10 ), InputSpace( Inputs.SelfIllumMask, ColorSpace.Srgb ), Suffix( Inputs.SelfIllumMask, "_selfillum" ), InputDefault( Inputs.SelfIllumMask, 0.0, 0.0, 0.0 ),
		Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.SelfIllumMask )] Texture2D SelfIllumMask;
	[Group( "Self Illum" ), Range( 0, 1 ), ShowIf( "SelfIllum != 0" )] float SelfIllumAlbedoFactor = 1;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float3 albedo = color.rgb * i.VertexTint.rgb * SrgbGammaToLinear( ColorTint );

		o.Opacity = AlphaTest ? color.a * i.VertexTint.a : i.VertexTint.a;
		if ( Translucent ) o.Opacity = i.VertexTint.a * color.a * OpacityScale;
		o.Additive = AdditiveBlend;
		o.Fog = FogEnabled;
		o.AlphaTestReference = AlphaTestReference;

		if ( SelfIllum )
		{
			float3 glow = i.Sample( SelfIllumMask, i.Uv, g_MapPorterTrilinear ).rgb;
			o.Emission = lerp( glow, glow * albedo, SelfIllumAlbedoFactor );
		}

		o.Normal = TransformNormal( i.Sample( Normal, i.Uv ).xyz * 2.0 - 1.0, i.Normal, i.TangentU, i.TangentV );

		o.Albedo = albedo;
		o.Roughness = 1;
		o.Specular = false;
	}
}
