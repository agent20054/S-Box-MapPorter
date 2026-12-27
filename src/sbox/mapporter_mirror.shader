// Written by MapPorter. The mirror in Source's LightmappedReflective material (lightmappedreflective_ps2x.fxc), which
// func_reflective_glass has: the scene seen from the other side of its plane, bent by the normal map and strongest at a
// glance. MpPrtMirrors draws it over the surface, which has its texture and light already.
// HEADER: Description = "MapPorter mirror";

import sbox.pass.v1;

struct MirrorVertex
{
	float3 vPositionWs : POSITION;
	float4 vUnused : COLOR0;
	float3 vNormalWs : NORMAL;
	float4 vUv : TEXCOORD0;
	float4 vUnused2 : TEXCOORD1;
	float4 vTangentWs : TANGENT0;
};

struct MirrorVaryings
{
	float2 vUv : TEXCOORD0;
	float3 vPositionWs : TEXCOORD1;
	float3 vNormalWs : TEXCOORD2;
	float4 vTangentWs : TEXCOORD3;
	float4 vPosition : SV_Position;
};

Texture2D Mirrored;		// the scene in the mirror, as linear light
Texture2D MirrorBump;
Texture2D MirrorMask;
[Attribute( "DepthChainDownsample" )] Texture2D ViewDepth; // the depth of the view, which every frame has
float3 MirrorEye = 0;		// the camera that drew it: where it is, where it looks, and across and down over half its view
float3 MirrorForward = 0;
float3 MirrorRight = 0;
float3 MirrorDown = 0;
float3 MirrorTint = 1;
float MirrorAmount = 0.8;	// how far the normal map bends it
float3 MirrorFresnel = 0;	// added at a glance, the power it grows with, seen head on
float4 MirrorFog = 0;		// start, end, thickest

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

[shader( "vertex" )]
MirrorVaryings MainVs( MirrorVertex i )
{
	MirrorVaryings o;
	o.vUv = i.vUv.xy;
	o.vPositionWs = i.vPositionWs;
	o.vNormalWs = i.vNormalWs;
	o.vTangentWs = i.vTangentWs;
	o.vPosition = Position3WsToPs( i.vPositionWs );
	return o;
}

[Blend( BlendMode.Additive ), NoDepthWrite, NoDepthTest, TwoSided]
[shader( "pixel" )]
float4 MainPs( MirrorVaryings i ) : SV_Target0
{
	float3 toEye = g_vCameraPositionWs - i.vPositionWs;
	float3 n = normalize( i.vNormalWs );
	if ( dot( toEye, n ) <= 0 ) discard;
	float2 pixel = i.vPosition.xy - g_vViewportOffset.xy;
	float depth = dot( -toEye, g_vCameraDirWs );
	// the depth is that of the pixel's corner, so the tolerance covers a pixel's step across a surface seen at a glance
	if ( DepthAt( pixel ) < depth - 0.5 - fwidth( depth ) ) discard;

	float4 bump = MirrorBump.Sample( g_sAniso, i.vUv );
	float3 bent = normalize( bump.xyz * 2 - 1 );
	// where this point is in the picture of the camera behind the mirror
	float3 seen = i.vPositionWs - MirrorEye;
	float2 uv = 0.5 + 0.5 * float2( dot( seen, MirrorRight ), dot( seen, MirrorDown ) ) / max( dot( seen, MirrorForward ), 0.001 );
	uv += bent.xy * bump.a * MirrorAmount;

	float3 view = normalize( toEye );
	float3 t = normalize( i.vTangentWs.xyz );
	float3 b = cross( n, t ) * i.vTangentWs.w;
	float facing = saturate( dot( float3( dot( view, t ), dot( view, b ), dot( view, n ) ), bent ) );
	float strength = MirrorFresnel.x * pow( 1 - facing, MirrorFresnel.y ) + MirrorFresnel.z;

	float3 c = Mirrored.SampleLevel( g_sBilinearClamp, uv, 0 ).rgb * MirrorTint * strength * MirrorMask.Sample( g_sAniso, i.vUv ).rgb;
	// fog makes what is added darker
	if ( MirrorFog.y > MirrorFog.x ) c *= 1 - min( saturate( ( depth - MirrorFog.x ) / ( MirrorFog.y - MirrorFog.x ) ), MirrorFog.z );
	return float4( c, 1 );
}
