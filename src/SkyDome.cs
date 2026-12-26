using System.Globalization;
using System.Text;

namespace MapPorter;

/// <summary>
/// The 2D sky as the furthest solid thing of a 3D skybox. Source draws the 2D sky first and the 3D skybox over it. s&box
/// draws a 3D skybox's 2D sky last, wherever nothing solid stands, so it paints over every see-through piece that has only
/// sky behind it: a glow on the horizon, a distant skyline, clouds. A dome with the same panorama around the skybox is
/// drawn with the solid things, and the see-through pieces blend over it as in Source.
/// </summary>
static class SkyDome
{
	/// <summary>In the skybox's units: beyond anything a Source map can hold (32768 across), within the camera's far plane (100000).</summary>
	const int Radius = 1000;
	const int Around = 128, Down = 64;

	public const string ObjectScale = "60,60,60";

	/// <summary>Writes the dome of a sky material made by <see cref="MaterialConverter"/> and returns its model, or null
	/// when the sky has no panorama of its own.</summary>
	public static string? Write( string assetsRoot, string skyVmat )
	{
		var sky = Path.GetFileNameWithoutExtension( skyVmat );
		var panorama = $"materials/skybox/{sky}_panorama.tga";
		if ( !File.Exists( Path.Combine( assetsRoot, panorama ) ) ) return null;

		// A solid material that shows the panorama and nothing else: fully self-lit, no light and no reflections (its
		// occlusion is 0 and covers direct light too), no fog, as the engine's own sky. Alpha test only picks the texture
		// format that keeps a smooth gradient smooth; every pixel is solid.
		var vmat = $"materials/skybox/{sky}_dome.vmat";
		WriteIfChanged( Path.Combine( assetsRoot, vmat ), string.Join( '\n',
			"// Converted Source skybox by MapPorter: the 2D sky behind the 3D skybox's see-through pieces",
			"Layer0",
			"{",
			"\tshader \"standard.vfx\"",
			"\tF_ALPHA_TEST 1",
			"\tF_RENDER_BACKFACES 1",
			"\tF_SELF_ILLUM 1",
			$"\tTextureColor \"{panorama}\"",
			"\tTextureTranslucency \"[1.000000 1.000000 1.000000 0.000000]\"",
			"\tTextureSelfIllumMask \"[1.000000 1.000000 1.000000 0.000000]\"",
			"\tg_flSelfIllumAlbedoFactor \"1\"",
			"\tTextureRoughness \"[1.000000 1.000000 1.000000 0.000000]\"",
			"\tTextureMetalness \"[0.000000 0.000000 0.000000 0.000000]\"",
			"\tTextureAmbientOcclusion \"[0.000000 0.000000 0.000000 0.000000]\"",
			"\tg_flAmbientOcclusionDirectDiffuse \"1\"",
			"\tg_flAmbientOcclusionDirectSpecular \"1\"",
			"\tg_bFogEnabled \"0\"",
			"}", "" ) );

		const string obj = "models/mapporter/skydome.obj";
		WriteIfChanged( Path.Combine( assetsRoot, obj ), Mesh() );
		var vmdl = $"models/mapporter/skydome_{sky}.vmdl";
		ModelConverter.WriteVmdl( Path.Combine( assetsRoot, vmdl ), obj, [vmat], false, "default", false );
		return vmdl;
	}

	static void WriteIfChanged( string path, string text )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		if ( !File.Exists( path ) || File.ReadAllText( path ) != text ) File.WriteAllText( path, text );
	}

	/// <summary>A sphere laid out like the panorama (<see cref="SkyStitcher"/>): +X in the middle, the top row straight up.</summary>
	static string Mesh()
	{
		var sb = new StringBuilder( "# the sky around a 3D skybox, by MapPorter\n" );
		string F( double v ) => v.ToString( "0.######", CultureInfo.InvariantCulture );
		for ( var y = 0; y <= Down; y++ )
			for ( var x = 0; x <= Around; x++ )
			{
				double u = (double)x / Around, v = (double)y / Down;
				double lon = Math.PI - u * 2 * Math.PI, lat = Math.PI / 2 - v * Math.PI;
				double dx = Math.Cos( lat ) * Math.Cos( lon ), dy = Math.Cos( lat ) * Math.Sin( lon ), dz = Math.Sin( lat );
				// the model files' axes: Source's Y, Z, X
				sb.Append( $"v {F( dy * Radius )} {F( dz * Radius )} {F( dx * Radius )}\n" );
				sb.Append( $"vn {F( -dy )} {F( -dz )} {F( -dx )}\n" );
				sb.Append( $"vt {F( u )} {F( 1 - v )}\n" );
			}
		sb.Append( "usemtl mat0\n" );
		int At( int x, int y ) => y * (Around + 1) + x + 1;
		for ( var y = 0; y < Down; y++ )
			for ( var x = 0; x < Around; x++ )
			{
				int a = At( x, y ), b = At( x + 1, y ), c = At( x + 1, y + 1 ), d = At( x, y + 1 );
				if ( y > 0 ) sb.Append( $"f {a}/{a}/{a} {c}/{c}/{c} {b}/{b}/{b}\n" );
				if ( y < Down - 1 ) sb.Append( $"f {a}/{a}/{a} {d}/{d}/{d} {c}/{c}/{c}\n" );
			}
		return sb.ToString();
	}
}
