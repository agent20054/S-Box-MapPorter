// Written by MapPorter. Source's glow sprites, spotlight cones, lasers and their halos (sprite_dx9.cpp, c_sprite.cpp,
// view_beams.cpp). Source adds them to the finished picture in gamma space, so MpPrtGlows draws them at Stage.EarlyUI,
// which blends that way, after the scene and before the colour correction.
// HEADER: Description = "MapPorter glows";

import sbox.pass.v1;

struct GlowVertex
{
	float3 vPositionWs : POSITION;	// where it is; a beam's start
	float4 vUnused : COLOR0;
	float3 vColor : NORMAL;			// the gamma space colour that is added
	float4 vCorner : TEXCOORD0;		// corner (-1 or 1), half size at the start, texture length
	float4 vKind : TEXCOORD1;		// what it is (below), size of the visibility test, brightness at the end of a beam, a laser's scroll speed
	float4 vEnd : TANGENT0;			// a beam's end
};

struct GlowVaryings
{
	float2 vUv : TEXCOORD0;
	float3 vColor : TEXCOORD1;
	float3 vPositionWs : TEXCOORD2;
	nointerpolation float2 vTest : TEXCOORD3; // 1: hidden pixel by pixel; the distance of the sprite, -1 for a laser, whose texture repeats
	float4 vPosition : SV_Position;
};

Texture2D Glow;
Texture2D ViewDepth;	// a copy of the scene's depth: over the finished picture there is no depth to test against
float4 GlowFog = 0;		// start, end, thickest
float UIGammaOutput = 0;

static const float KIND_WORLD_GLOW = 0;	// render mode 9: its size is in the world
static const float KIND_GLOW = 1;		// render mode 3: its size is on the screen
static const float KIND_ADD = 2;		// render mode 5: hidden like any surface
static const float KIND_BEAM = 3;		// a laser
static const float KIND_CONE = 4;		// a point_spotlight's cone
static const float KIND_HALO = 5;		// the glow at a point_spotlight's lamp

// How far in front of the viewer the surface at a pixel is
float DepthAt( float2 pixel )
{
	float d = ViewDepth.Load( int3( pixel, 0 ) ).r;
	// what the player holds is drawn in the nearest 1% (sbox/classes/depth.slangh)
	if ( d > 0.99 ) d = RemapValClamped( d, 0.99, 1.0, g_flViewportMinZ, g_flViewportMaxZ );
	d = RemapValClamped( d, g_flViewportMinZ, g_flViewportMaxZ, 0.0, 1.0 );
	float2 ndc = pixel * g_vInvViewportSize * float2( 2, -2 ) + float2( -1, 1 );
	float4 p = mul( g_matProjectionToWorld, float4( ndc, d, 1 ) );
	return dot( p.xyz / max( p.w, 1e-10 ), g_vCameraDirWs );
}

// How much of the test square around a glow can be seen (PixelVisibility_DrawProxy, GetFractionVisible)
float Visible( float3 origin, float size )
{
	float3 toGlow = origin - g_vCameraPositionWs;
	float away = length( toGlow );
	float4 middle = Position3WsToPs( origin );
	if ( middle.w < 1 ) return 0;

	// the square covers 25 pixels at least
	float3 right = normalize( cross( g_vCameraDirWs, g_vCameraUpDirWs ) );
	float4 aside = Position3WsToPs( origin + right );
	float pixels = abs( aside.x / aside.w - middle.x / middle.w ) * g_vViewportSize.x;
	float half = ( size * pixels < 25 ? 25 / max( pixels, 0.0001 ) : size ) * 0.707107;
	float3 at = origin - toGlow / max( away, 0.001 ) * size;
	float4 clip = Position3WsToPs( at );
	if ( clip.w < 1 ) return 0;
	float2 extent = half * pixels * 0.5 * middle.w / clip.w;
	float2 pixel = ( clip.xy / clip.w * float2( 0.5, -0.5 ) + 0.5 ) * g_vViewportSize;

	float seen = 0, onScreen = 0;
	for ( int y = 0; y < 5; y++ )
	{
		for ( int x = 0; x < 5; x++ )
		{
			float2 p = pixel + ( float2( x, y ) * 0.5 - 1 ) * extent;
			if ( any( p < 0 ) || any( p >= g_vViewportSize ) ) continue;
			onScreen++;
			if ( DepthAt( p ) >= dot( at - g_vCameraPositionWs, g_vCameraDirWs ) - 0.5 ) seen++;
		}
	}
	if ( onScreen == 0 ) return 0;
	float fraction = seen / onScreen;
	return ( fraction >= 0.95 ? 1 : fraction ) * onScreen / 25;
}

[shader( "vertex" )]
GlowVaryings MainVs( GlowVertex i )
{
	GlowVaryings o;
	float kind = i.vKind.x;
	float2 corner = i.vCorner.xy;
	float size = i.vCorner.z;
	float3 eye = g_vCameraPositionWs;
	float3 p = i.vPositionWs;
	float3 color = i.vColor;
	float bright = 1, fade = 1;

	if ( kind == KIND_BEAM || kind == KIND_CONE )
	{
		// a flat strip along the beam that turns to face the viewer
		float3 along = i.vEnd.xyz - p;
		float3 across = normalize( cross( along, p - eye ) );
		if ( kind == KIND_CONE )
		{
			// Source thins a cone out as the viewer comes close to its line
			float3 dir = normalize( along );
			float3 off = eye - p;
			float toLine = length( off - dir * dot( off, dir ) );
			bright = saturate( ( toLine - size ) / ( 3 * size ) );
		}
		bool atEnd = corner.y > 0;
		p = ( atEnd ? i.vEnd.xyz : p ) + across * corner.x * size;
		if ( atEnd ) fade = i.vKind.z;
		// the texture runs along a laser by the square of its speed (CViewRenderBeams::SetupBeam, DrawSegs)
		o.vUv = float2( corner.x * 0.5 + 0.5, ( atEnd ? i.vCorner.w : 0 ) + frac( g_flTime * i.vKind.w * i.vKind.w ) );
		o.vTest = float2( 1, kind == KIND_BEAM ? -1 : 0 );
	}
	else
	{
		float away = distance( eye, p );
		if ( kind == KIND_HALO )
		{
			// brightest when looking into the lamp, and larger close to the cone's line
			float3 dir = normalize( i.vEnd.xyz - p );
			float3 off = eye - p;
			float facing = max( dot( dir, off / max( away, 0.001 ) ), 0 ) * 2;
			float toLine = length( off - dir * dot( off, dir ) );
			float wide = i.vCorner.w;
			size *= clamp( 1 + ( 4 * wide - toLine ) / ( 3.5 * wide ), 1, 2 );
			bright = facing > 0 ? saturate( facing * facing ) * Visible( p, i.vKind.y ) : 0;
		}
		else if ( kind != KIND_ADD )
		{
			bright = saturate( 1440000.0 / max( away * away, 1 ) ) * Visible( p, i.vKind.y );
			if ( kind == KIND_GLOW ) size *= away / 200;
		}
		float3 right = normalize( cross( g_vCameraDirWs, g_vCameraUpDirWs ) );
		o.vTest = float2( kind == KIND_ADD ? 1 : 0, dot( p - eye, g_vCameraDirWs ) );
		p += ( right * corner.x + g_vCameraUpDirWs * corner.y ) * size;
		o.vUv = corner * float2( 0.5, -0.5 ) + 0.5;
	}

	// fog makes what is added darker
	if ( GlowFog.y > GlowFog.x )
	{
		float depth = dot( p - eye, g_vCameraDirWs );
		bright *= 1 - min( saturate( ( depth - GlowFog.x ) / ( GlowFog.y - GlowFog.x ) ), GlowFog.z );
	}

	o.vColor = color * bright * fade;
	o.vPositionWs = p;
	o.vPosition = bright > 0 ? Position3WsToPs( p ) : float4( 0, 0, -1, 1 );
	return o;
}

[Blend( BlendMode.Additive ), NoDepthWrite, NoDepthTest, TwoSided]
[shader( "pixel" )]
float4 MainPs( GlowVaryings i ) : SV_Target0
{
	float depth = DepthAt( i.vPosition.xy - g_vViewportOffset.xy );
	float mine = i.vTest.x > 0 ? dot( i.vPositionWs - g_vCameraPositionWs, g_vCameraDirWs ) : i.vTest.y;
	// a glow shines over what is in front of it, but not over what the player holds
	if ( depth < ( i.vTest.x > 0 ? mine : min( mine, 40 ) ) ) discard;

	// raw values: Source reads these textures without decoding them ($nosrgb)
	float3 c = ( i.vTest.y < 0 ? Glow.Sample( g_sBilinearWrap, i.vUv ) : Glow.Sample( g_sBilinearClamp, i.vUv ) ).rgb * i.vColor;
	return float4( UIGammaOutput > 0 ? c : SrgbGammaToLinear( c ), 1 );
}
