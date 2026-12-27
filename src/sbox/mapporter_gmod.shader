// Written by MapPorter. Draws a surface the way the Source engine's LightmappedGeneric, WorldVertexTransition,
// VertexLitGeneric and UnlitGeneric do: its texture times the light the map's own compiler stored for it, with the
// reflection of its env_cubemap on top. s&box adds only what the map can't hold: moving lights, decals and fog.
import sbox.surface.v1;

// One texel a vertex: the light on every prop, as the map stores it (pow( light, 1 / 2.2 ) / 2)
[Attribute( "GmodVertexLight" )] Texture2D g_tGmodVertexLight;
// Where this object's vertices start in it
[Attribute( "GmodLightBase" )] float g_flGmodLightBase = 0;
// The env_cubemap an object reflects, all of it the same one. The world's surfaces mostly have theirs in their material
[Attribute( "GmodEnv" ), Srgb] TextureCube g_tGmodEnv;
// While a mirror is drawn: its plane. A camera behind it is the one looking out of the mirror
[Attribute( "GmodMirror" )] float4 g_vGmodMirror = 0;

public struct GmodVaryings
{
	// Props: the vertex's number in three bytes coming in, its light going out. The world: w is the blend of the two textures
	public float4 Light : COLOR0;
}

[Features( FeatureSet.Common ), VertexLayout( VertexLayout.Common ), Stream( Stream.Color ), Stream( Stream.SecondaryUv )]
public struct MapPorterGmod : ISurface
{
	typealias Varyings = GmodVaryings;

	[Feature, AlphaTest] bool AlphaTest;
	[Feature, Blend( BlendMode.Alpha )] bool Translucent;
	[Feature, Blend( BlendMode.Additive )] bool AdditiveBlend;
	[Feature, TwoSided] bool RenderBackfaces;

	[Srgb, Opacity] Texture2D Base;
	[Srgb] Texture2D Base2;
	[Srgb] Texture2D Lightmap;
	Texture2D Bump;
	Texture2D Detail;
	Texture2D EnvMask;
	Texture2D SelfIllumMask;
	[Srgb] TextureCube Env;

	float3 Tint = 1;
	float3 SelfIllumTint = 1;
	float3 EnvTint = 0;
	float LightSource = 0;        // 0: none, drawn at full brightness; 1: the lightmap; 2: the light of its vertices
	float TwoTextures = 0;
	float DetailScale = 4;
	float DetailBlend = 0;
	float DetailGlow = 0;         // a detail texture that glows on top of the surface
	float SelfIllum = 0;
	float SelfIllumMasked = 0;    // where it glows is in SelfIllumMask, not in the alpha of Base
	float OwnEnv = 0;             // it reflects Env, not the cubemap by the object
	float Alpha = 1;
	float UseBump = 0;
	float NormalAlphaMask = 0;
	float BaseAlphaMask = 0;
	float EnvContrast = 0;
	float EnvSaturation = 1;
	float Fresnel = 1;
	float UseAlpha = 0;
	float AlphaCutoff = 0.5;
	float AdditiveSurface = 0;
	float Fogged = 1;

	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		if ( dot( g_vGmodMirror.xyz, v.Camera ) < g_vGmodMirror.w && dot( g_vGmodMirror.xyz, v.Position ) < g_vGmodMirror.w - 1 )
			v.Position = asfloat( 0x7fc00000 );
		if ( LightSource < 1.5 ) return;
		int index = (int)( g_flGmodLightBase + dot( round( values.Light.rgb * 255 ), float3( 1, 256, 65536 ) ) + 0.5 );
		uint width, height;
		g_tGmodVertexLight.GetDimensions( width, height );
		float3 stored = g_tGmodVertexLight.Load( int3( index % (int)width, index / (int)width, 0 ) ).rgb;
		values.Light = float4( pow( stored * 2, 2.2 ), 0 );
	}

	float4 BaseTexel( SurfaceInput<Varyings> i )
	{
		float4 texel = i.Sample( Base, i.Uv );
		if ( TwoTextures > 0 ) texel = lerp( texel, i.Sample( Base2, i.Uv ), saturate( i.Varyings.Light.w ) );
		return texel;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 texel = BaseTexel( i );
		float3 detail = i.SampleGrad( Detail, i.Uv * DetailScale, i.UvDdx * DetailScale, i.UvDdy * DetailScale ).rgb;
		o.Albedo = texel.rgb * Tint * i.VertexTint.rgb * lerp( float3( 1 ), 2 * detail, DetailBlend );
		o.Opacity = lerp( 1, texel.a, UseAlpha ) * Alpha * i.VertexTint.a;
		o.AlphaTestReference = AlphaCutoff;
		o.Roughness = 1;
		o.Specular = false;
		o.Additive = AdditiveSurface > 0;
	}

	float3 Reflection( SurfaceInput<Varyings> i, float baseAlpha )
	{
		float4 n = i.Sample( Bump, i.Uv );
		float3 t = lerp( float3( 0, 0, 1 ), n.xyz * 2 - 1, UseBump );
		float3 normal = i.TangentU * t.x + i.TangentV * t.y + i.Normal * t.z;
		float3 direction = 2 * dot( normal, i.View ) * normal - i.View * dot( normal, normal );
		float3 seen = OwnEnv > 0 ? i.Sample( Env, direction ).rgb : g_tGmodEnv.Sample( g_MaterialFiltering, direction ).rgb;
		float3 light = seen * i.Sample( EnvMask, i.Uv ).rgb * EnvTint
			* lerp( 1, n.a, NormalAlphaMask ) * lerp( 1, 1 - baseAlpha, BaseAlphaMask );
		light = lerp( light, light * light, EnvContrast );
		light = lerp( float3( dot( light, float3( 0.299, 0.587, 0.114 ) ) ), light, EnvSaturation );
		float facing = saturate( 1 - dot( normalize( normal ), i.View ) );
		return light * lerp( pow( facing, 5 ), 1, Fresnel );
	}

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
		Evaluate( i, o );
		o = lighting.ApplyDecals( o );
		float baseAlpha = BaseTexel( i ).a;

		float3 light = 1;
		if ( LightSource > 1.5 ) light = i.Varyings.Light.rgb;
		else if ( LightSource > 0.5 ) light = i.SampleLevel( Lightmap, i.Uv2, 0 ).rgb * 4.5947934;

		if ( LightSource > 0.5 )
		{
			LightLayer layer = {};
			layer.Normal = i.Normal;
			layer.DiffuseNormal = i.Normal;
			layer.Roughness = 1;
			layer.SpecularColor = 0;
			layer.Indirect = false;
			light += lighting.Light( layer ).Diffuse;
		}

		float3 glow = lerp( float3( baseAlpha ), i.Sample( SelfIllumMask, i.Uv ).rgb, SelfIllumMasked );
		float3 color = lerp( o.Albedo * light, o.Albedo * SelfIllumTint, SelfIllum * glow ) + o.Emission;
		if ( DetailGlow > 0 )
		{
			float3 detail = i.SampleGrad( Detail, i.Uv * DetailScale, i.UvDdx * DetailScale, i.UvDdy * DetailScale ).rgb;
			color += DetailGlow * lerp( detail / 12.92, pow( ( detail + 0.055 ) / 1.055, 2.4 ), step( 0.04045, detail ) );
		}
		if ( any( EnvTint > 0 ) ) color += Reflection( i, baseAlpha );
		if ( Fogged > 0 && lighting.FogEnabled() ) color = lighting.VolumetricFog( lighting.Fog( color ) );
		return float4( color, o.Opacity );
	}
}
