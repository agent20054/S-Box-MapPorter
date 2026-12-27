using System;
using System.Collections.Generic;

/// <summary>Written by MapPorter. Loads GMod's ambient light for models (the BSP's leaf ambient cubes, resampled on a grid)
/// into the light probe volume on this object, so props and players are lit as in GMod.</summary>
public sealed class MpPrtAmbientProbes : Component, Component.ExecuteInEditor
{
	[Property] public string DataPath { get; set; } = "";
	/// <summary>Changes with the file's content: the editor keeps files it has read, so a new bake needs a new key.</summary>
	[Property] public string Stamp { get; set; } = "";
	[Property] public int Cells { get; set; } = 16;
	[Property] public int Offset { get; set; } = 0;
	/// <summary>Lights the map can turn off here, and where in the file the probes are for every combination of them:
	/// "style,style:offset,offset,offset,offset" (a bit per light; the last one is all of them on).</summary>
	[Property] public string Switched { get; set; } = "";
	/// <summary>Instead of a file: one ambient cube, 18 numbers (+X +Y +Z -X -Y -Z, RGB each).</summary>
	[Property] public string Cube { get; set; } = "";

	static readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
	static readonly Dictionary<string, int> Loaded = new Dictionary<string, int>();
	// every volume here has no baked direct lights, so all of them share one pair of empty index/strength textures
	// per size: s&box has a fixed number of texture slots, and a map can have thousands of these volumes
	static readonly Dictionary<int, Texture> Zeros = new Dictionary<int, Texture>();

	Texture own;
	// every combination of the lights that can be turned off here, made when the map loads: a switch only picks another one
	string[] styles;
	Texture[] states;
	int state;

	public bool Has( int style ) { return states != null && Array.IndexOf( styles, style.ToString() ) >= 0; }

	/// <summary>Takes a light of the map out of these probes, or puts it back.</summary>
	public void Switch( int style, bool on )
	{
		if ( !Has( style ) ) return;
		int bit = 1 << Array.IndexOf( styles, style.ToString() );
		int next = on ? state | bit : state & ~bit;
		if ( next == state ) return;
		state = next;
		var volume = GameObject.Components.Get<LightProbeVolume>();
		if ( volume != null ) volume.Texture = states[state];
	}

	/// <summary>Probes the file holds the way the graphics card takes them: nothing to work out.</summary>
	Texture Ready( byte[] raw, int at )
	{
		var data = new byte[Cells * Cells * Cells * 48];
		Array.Copy( raw, at, data, 0, data.Length );
		return Texture.CreateVolume( Cells, Cells, Cells * 6, ImageFormat.RGBA16161616F ).WithData( data ).Finish();
	}

	static Texture ZeroTexture( int n )
	{
		Texture t;
		if ( Zeros.TryGetValue( n, out t ) && t != null && t.IsValid && !t.IsError ) return t;
		t = Texture.CreateVolume( n, n, n, ImageFormat.RGBA8888 ).WithData( new byte[n * n * n * 4] ).Finish();
		Zeros[n] = t;
		return t;
	}

	protected override void OnDestroy()
	{
		if ( own == null ) return;
		var volume = GameObject.Components.Get<LightProbeVolume>();
		if ( volume != null && (volume.Texture == own || states != null && volume.Texture == states[state]) ) volume.Texture = null;
		if ( states != null ) for ( int i = 0; i < states.Length - 1; i++ ) states[i].Dispose();
		states = null;
		own.Dispose();
		own = null;
	}

	protected override void OnEnabled()
	{
		var volume = GameObject.Components.Get<LightProbeVolume>();
		if ( volume == null ) return;
		if ( volume.Texture != null && !volume.Texture.IsError ) return;
		try
		{
			if ( !string.IsNullOrEmpty( Cube ) )
			{
				var parts = Cube.Split( ',' );
				if ( parts.Length < 18 ) return;
				var cd = new byte[6 * 8];
				for ( var f = 0; f < 6; f++ )
				{
					for ( var ch = 0; ch < 3; ch++ ) Put( cd, f * 8 + ch * 2, float.Parse( parts[f * 3 + ch], System.Globalization.CultureInfo.InvariantCulture ) );
					Put( cd, f * 8 + 6, 1f );
				}
				volume.IndicesTexture = ZeroTexture( 1 );
				volume.ScalarsTexture = ZeroTexture( 1 );
				own = Texture.CreateVolume( 1, 1, 6, ImageFormat.RGBA16161616F ).WithData( cd ).Finish();
				volume.Texture = own;
				return;
			}
			// maps converted before v144 have the probes in a smaller form, which takes a script long to read
			bool ready = DataPath.EndsWith( "_half.txt" );
			byte[] raw;
			if ( !Files.TryGetValue( DataPath + Stamp, out raw ) )
			{
				if ( !FileSystem.Mounted.FileExists( DataPath ) ) { Log.Warning( "MapPorter: ambient light file not found: " + DataPath ); return; }
				raw = ready ? FileSystem.Mounted.ReadAllBytes( DataPath ).ToArray() : Convert.FromBase64String( FileSystem.Mounted.ReadAllText( DataPath ) );
				Files[DataPath + Stamp] = raw;
			}
			var n = Cells;
			var texels = n * n * n * 6;
			if ( ready )
			{
				volume.IndicesTexture = ZeroTexture( n );
				volume.ScalarsTexture = ZeroTexture( n );
				own = Ready( raw, Offset );
				volume.Texture = own;
				if ( Switched == "" || Scene.IsEditor ) return;
				string[] parts = Switched.Split( ':' );
				string[] offsets = parts[1].Split( ',' );
				Texture[] all = new Texture[offsets.Length];
				for ( int i = 0; i < all.Length - 1; i++ ) all[i] = Ready( raw, offsets[i].ToInt() );
				all[all.Length - 1] = own;
				styles = parts[0].Split( ',' );
				state = all.Length - 1;
				states = all;
				return;
			}
			if ( raw.Length < Offset + texels * 4 ) { Log.Warning( "MapPorter: ambient light file is the wrong size" ); return; }
			var data = new byte[texels * 8];
			for ( var t = 0; t < texels; t++ )
			{
				var o = Offset + t * 4;
				var scale = MathF.Pow( 2f, (float)(sbyte)raw[o + 3] ) / 255f;
				Put( data, t * 8, raw[o] * scale );
				Put( data, t * 8 + 2, raw[o + 1] * scale );
				Put( data, t * 8 + 4, raw[o + 2] * scale );
				Put( data, t * 8 + 6, 1f );
			}
			// no baked direct lights in this volume: light index 0 at strength 0
			volume.IndicesTexture = ZeroTexture( n );
			volume.ScalarsTexture = ZeroTexture( n );
			own = Texture.CreateVolume( n, n, n * 6, ImageFormat.RGBA16161616F ).WithData( data ).Finish();
			volume.Texture = own;
			int count;
			Loaded.TryGetValue( DataPath, out count );
			Loaded[DataPath] = count + 1;
			if ( count == 0 )
			{
				// one probe's brightness, so the log shows the data arrived
				var o = Offset + (n * n * (n / 2) + n * (n / 2) + n / 2) * 4;
				var sc = MathF.Pow( 2f, (float)(sbyte)raw[o + 3] ) / 255f;
				Log.Info( "MapPorter: GMod ambient light loaded from " + DataPath + " (first volume's middle probe +X: " + (raw[o] * sc) + ", " + (raw[o + 1] * sc) + ", " + (raw[o + 2] * sc) + ")" );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( "MapPorter: couldn't load ambient light: " + e.Message );
		}
	}

	/// <summary>A float as a 16-bit half, little endian.</summary>
	static void Put( byte[] d, int o, float v )
	{
		var i = BitConverter.SingleToInt32Bits( v );
		var sign = (i >> 16) & 0x8000;
		var e = ((i >> 23) & 0xff) - 127 + 15;
		var m = i & 0x7fffff;
		int h;
		if ( e <= 0 ) h = sign;
		else if ( e >= 31 ) h = sign | 0x7bff;
		else h = sign | (e << 10) | (m >> 13);
		d[o] = (byte)(h & 0xff);
		d[o + 1] = (byte)(h >> 8);
	}
}
