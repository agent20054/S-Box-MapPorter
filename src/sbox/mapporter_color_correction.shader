// Written by MapPorter. Source's colour correction: up to four 32x32x32 lookup tables, blended by weight over the
// finished image. As in Source the tables are indexed by the displayed (gamma space) colour.
// HEADER: Description = "MapPorter colour correction";

import sbox.post.v1;

public struct MapPorterColorCorrection : IPostProcess
{
	Texture2D Lut0;
	Texture2D Lut1;
	Texture2D Lut2;
	Texture2D Lut3;
	float4 LutWeights = float4( 0, 0, 0, 0 );

	public float4 Shade( PostInput i )
	{
		float4 scene = i.Scene( i.Uv );
		float3 c = SrgbLinearToGamma( saturate( scene.rgb ) );

		float3 result = c * saturate( 1.0 - dot( LutWeights, float4( 1, 1, 1, 1 ) ) );
		if ( LutWeights.x > 0 ) result += Lookup( Lut0, c ) * LutWeights.x;
		if ( LutWeights.y > 0 ) result += Lookup( Lut1, c ) * LutWeights.y;
		if ( LutWeights.z > 0 ) result += Lookup( Lut2, c ) * LutWeights.z;
		if ( LutWeights.w > 0 ) result += Lookup( Lut3, c ) * LutWeights.w;

		return float4( SrgbGammaToLinear( saturate( result ) ), scene.a );
	}
}

// the table is a 1024x32 strip: 32 slices of blue side by side, red across each slice, green down
float3 Lookup( Texture2D lut, float3 c )
{
	float3 p = c * 31.0;
	float slice = min( floor( p.b ), 30.0 );
	float2 uv = float2( slice * 32.0 + p.r + 0.5, p.g + 0.5 ) / float2( 1024.0, 32.0 );
	float3 a = lut.SampleLevel( g_sBilinearClamp, uv, 0 ).rgb;
	float3 b = lut.SampleLevel( g_sBilinearClamp, uv + float2( 1.0 / 32.0, 0 ), 0 ).rgb;
	return lerp( a, b, p.b - slice );
}
