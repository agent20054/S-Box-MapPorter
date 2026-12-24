using System;
using System.Collections.Generic;
using Sandbox.Rendering;

/// <summary>Written by MapPorter. Draws the map's color_correction entities the way Source does: up to four lookup tables
/// at once, each by its weight, over the finished image.</summary>
public sealed class MpPrtColorGrade : BasePostProcess
{
	static readonly Dictionary<string, Texture> Tables = new Dictionary<string, Texture>();

	CommandList pass;
	bool failed;

	static Texture Table( string path )
	{
		Texture t;
		if ( Tables.TryGetValue( path, out t ) && (t == null || t.IsValid) ) return t;
		t = null;
		if ( FileSystem.Mounted.FileExists( path ) )
		{
			byte[] data = Convert.FromBase64String( FileSystem.Mounted.ReadAllText( path ) );
			if ( data.Length == 1024 * 32 * 4 ) t = Texture.Create( 1024, 32, ImageFormat.RGBA8888 ).WithData( data ).Finish();
		}
		if ( t == null ) Log.Warning( "MapPorter: colour correction table not found: " + path );
		Tables[path] = t;
		return t;
	}

	public override void Render()
	{
		if ( failed ) return;
		Texture[] luts = new Texture[4];
		float[] weights = new float[4];
		int n = 0;
		float total = 0;
		foreach ( MpPrtColorCorrection cc in Scene.GetAllComponents<MpPrtColorCorrection>() )
		{
			if ( n >= 4 ) break;
			float w = cc.Weight( Camera.WorldPosition );
			if ( w <= 0 ) continue;
			Texture t = Table( cc.TablePath );
			if ( t == null ) continue;
			luts[n] = t;
			weights[n] = w;
			total += w;
			n++;
		}
		if ( n == 0 ) return;
		// more than a full correction in all: scaled back to one, as the engine does
		float scale = total > 1 ? 1 / total : 1;
		for ( int i = 0; i < 4; i++ ) Attributes.Set( "Lut" + i, i < n ? luts[i] : luts[0] );
		Attributes.Set( "LutWeights", new Vector4( weights[0] * scale, weights[1] * scale, weights[2] * scale, weights[3] * scale ) );

		if ( pass == null )
		{
			Material m = Material.FromShader( "shaders/mapporter/mapporter_color_correction.shader" );
			if ( m == null || m.IsError ) { failed = true; Log.Warning( "MapPorter: the colour correction shader didn't load" ); return; }
			pass = new CommandList( "MapPorter colour correction" );
			pass.Attributes.GrabFrameTexture( "ColorBuffer" );
			pass.Blit( m, Attributes );
			Log.Info( "MapPorter: colour correction on, " + n + " table(s)" );
		}
		InsertCommandList( pass, Stage.AfterPostProcess, 4000, "MapPorter colour correction" );
	}
}
