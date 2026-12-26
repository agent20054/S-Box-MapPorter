namespace MapPorter;

/// <summary>Decodes the largest mip of a Source VTF (frame 0, face 0, slice 0) to RGBA8.</summary>
static class Vtf
{
	public sealed record Image( int Width, int Height, byte[] Rgba, bool HasAlpha, bool IsEnvmap, int Flags );

	// IMAGE_FORMAT_* values
	const int RGBA8888 = 0, ABGR8888 = 1, RGB888 = 2, BGR888 = 3, RGB565 = 4, I8 = 5, IA88 = 6, P8 = 7, A8 = 8,
		RGB888_BLUESCREEN = 9, BGR888_BLUESCREEN = 10, ARGB8888 = 11, BGRA8888 = 12, DXT1 = 13, DXT3 = 14, DXT5 = 15,
		BGRX8888 = 16, BGR565 = 17, BGRX5551 = 18, BGRA4444 = 19, DXT1_ONEBITALPHA = 20, BGRA5551 = 21, UV88 = 22,
		UVWQ8888 = 23, RGBA16161616F = 24, RGBA16161616 = 25, UVLX8888 = 26;

	public const int FlagEnvmap = 0x4000, FlagOneBitAlpha = 0x1000, FlagEightBitAlpha = 0x2000, FlagNormal = 0x80, FlagNoMip = 0x100;

	static int BlockBytes( int format ) => format switch { DXT1 or DXT1_ONEBITALPHA => 8, DXT3 or DXT5 => 16, _ => 0 };

	static int Bpp( int format ) => format switch
	{
		RGBA8888 or ABGR8888 or ARGB8888 or BGRA8888 or BGRX8888 or UVWQ8888 or UVLX8888 => 4,
		RGB888 or BGR888 or RGB888_BLUESCREEN or BGR888_BLUESCREEN => 3,
		RGB565 or BGR565 or BGRX5551 or BGRA4444 or BGRA5551 or IA88 or UV88 => 2,
		I8 or A8 or P8 => 1,
		RGBA16161616F or RGBA16161616 => 8,
		_ => throw new NotSupportedException( $"VTF format {format}" )
	};

	static long Size( int format, int w, int h )
	{
		var block = BlockBytes( format );
		return block > 0 ? (long)Math.Max( 1, (w + 3) / 4 ) * Math.Max( 1, (h + 3) / 4 ) * block : (long)w * h * Bpp( format );
	}

	/// <summary>A cubemap's mean colour over its six faces (linear), or null when it isn't one we can read.</summary>
	/// <summary>A cubemap's average colour (linear) to each side: +X -X +Y -Y +Z -Z, the order its faces are stored in.
	/// Null when the texture isn't a cubemap.</summary>
	public static System.Numerics.Vector3[]? CubeSides( byte[] d )
	{
		try
		{
			var sides = new System.Numerics.Vector3[6];
			for ( var f = 0; f < 6; f++ )
			{
				var img = Decode( d, f );
				if ( !img.IsEnvmap ) return null;
				for ( var i = 0; i < img.Rgba.Length; i += 4 )
					sides[f] += new System.Numerics.Vector3( MathF.Pow( img.Rgba[i] / 255f, 2.2f ), MathF.Pow( img.Rgba[i + 1] / 255f, 2.2f ), MathF.Pow( img.Rgba[i + 2] / 255f, 2.2f ) );
				sides[f] /= img.Rgba.Length / 4;
			}
			return sides;
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException ) { return null; }
	}

	public static System.Numerics.Vector3? CubeAverage( byte[] d )
	{
		try
		{
			var sum = System.Numerics.Vector3.Zero; var n = 0;
			for ( var f = 0; f < 6; f++ )
			{
				var img = Decode( d, f );
				for ( var i = 0; i < img.Rgba.Length; i += 4 )
					sum += new System.Numerics.Vector3( MathF.Pow( img.Rgba[i] / 255f, 2.2f ), MathF.Pow( img.Rgba[i + 1] / 255f, 2.2f ), MathF.Pow( img.Rgba[i + 2] / 255f, 2.2f ) );
				n += img.Rgba.Length / 4;
				if ( !img.IsEnvmap ) break;
			}
			return n > 0 ? sum / n : null;
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException ) { return null; }
	}

	/// <summary>How much more the average of the squares of a cubemap's colours is than the square of their average.</summary>
	public static System.Numerics.Vector3 CubeSquares( byte[] d )
	{
		if ( CubeAverage( d ) is not { } avg ) return System.Numerics.Vector3.One;
		var sum = System.Numerics.Vector3.Zero; var n = 0;
		for ( var f = 0; f < 6; f++ )
		{
			var img = Decode( d, f );
			for ( var i = 0; i < img.Rgba.Length; i += 4 )
				sum += new System.Numerics.Vector3( MathF.Pow( img.Rgba[i] / 255f, 4.4f ), MathF.Pow( img.Rgba[i + 1] / 255f, 4.4f ), MathF.Pow( img.Rgba[i + 2] / 255f, 4.4f ) );
			n += img.Rgba.Length / 4;
			if ( !img.IsEnvmap ) break;
		}
		return System.Numerics.Vector3.Max( System.Numerics.Vector3.One, sum / n / System.Numerics.Vector3.Max( avg * avg, new System.Numerics.Vector3( 1e-6f ) ) );
	}

	public static Image Decode( byte[] d ) => Decode( d, 0 );

	/// <summary>How many copies (mips) of a texture a VTF holds; 1 when the game only ever uses the full one.</summary>
	public static (int W, int H, int Mips)? Sizes( byte[] d )
	{
		if ( d.Length < 64 || d[0] != 'V' || d[1] != 'T' || d[2] != 'F' ) return null;
		var noMips = (BitConverter.ToInt32( d, 20 ) & FlagNoMip) != 0;
		return (BitConverter.ToUInt16( d, 16 ), BitConverter.ToUInt16( d, 18 ), noMips ? 1 : Math.Max( 1, (int)d[56] ));
	}

	/// <summary>A texture as the game shows it from far away, lod steps down its mips: the last whole step's stored copy, made
	/// as bright as the mix of that one and the next the game draws. byAlpha: only what isn't see-through counts.</summary>
	public static Image DecodeFar( byte[] d, float lod, bool normal, bool byAlpha )
	{
		if ( Sizes( d ) is not { } size || size.Mips < 2 || lod <= 0 ) return Decode( d );
		var mip = Math.Min( (int)lod, size.Mips - 1 );
		while ( mip > 0 && Math.Min( size.W >> mip, size.H >> mip ) < 4 ) mip--;
		var img = Decode( d, 0, mip );
		if ( normal || mip + 1 >= size.Mips ) return img;
		System.Numerics.Vector3 have = Mean( img ), next = Mean( Decode( d, 0, mip + 1 ) );
		var want = System.Numerics.Vector3.Lerp( have, next, Math.Clamp( lod - mip, 0, 1 ) );
		var rgba = (byte[])img.Rgba.Clone();
		float[] k = [have.X > 1e-5f ? want.X / have.X : 1, have.Y > 1e-5f ? want.Y / have.Y : 1, have.Z > 1e-5f ? want.Z / have.Z : 1];
		for ( var i = 0; i < rgba.Length; i++ )
			if ( i % 4 != 3 ) rgba[i] = (byte)Math.Clamp( MathF.Round( rgba[i] * MathF.Pow( k[i % 4], 1 / 2.2f ) ), 0, 255 );
		return img with { Rgba = rgba };

		System.Numerics.Vector3 Mean( Image m )
		{
			var sum = new double[3]; double weight = 0;
			for ( var i = 0; i < m.Rgba.Length; i += 4 )
			{
				var a = byAlpha && m.HasAlpha ? m.Rgba[i + 3] / 255.0 : 1;
				for ( var c = 0; c < 3; c++ ) sum[c] += a * Math.Pow( m.Rgba[i + c] / 255.0, 2.2 );
				weight += a;
			}
			return weight <= 0 ? default : new( (float)(sum[0] / weight), (float)(sum[1] / weight), (float)(sum[2] / weight) );
		}
	}

	public static Image Decode( byte[] d, int face, int mip = 0 )
	{
		var (offset, size, width, height, format, flags, envmap) = Locate( d, face, mip );
		var rgba = ToRgba( d.AsSpan( (int)offset, (int)size ), format, width, height );
		return new Image( width, height, rgba, HasAlpha( format, flags ), envmap, flags );
	}

	static bool HasAlpha( int format, int flags ) => (flags & (FlagOneBitAlpha | FlagEightBitAlpha)) != 0
		|| format is DXT3 or DXT5 or BGRA8888 or RGBA8888 or ABGR8888 or ARGB8888 or BGRA4444 or BGRA5551 or IA88 or A8 or DXT1_ONEBITALPHA;

	/// <summary>Where one mip of one face (of the first frame) is in the file, its size there and in pixels.</summary>
	static (long Offset, long Size, int Width, int Height, int Format, int Flags, bool Envmap) Locate( byte[] d, int face, int mip )
	{
		if ( d.Length < 64 || d[0] != 'V' || d[1] != 'T' || d[2] != 'F' ) throw new InvalidDataException( "Not a VTF" );
		int major = BitConverter.ToInt32( d, 4 ), minor = BitConverter.ToInt32( d, 8 );
		int headerSize = BitConverter.ToInt32( d, 12 );
		int width = BitConverter.ToUInt16( d, 16 ), height = BitConverter.ToUInt16( d, 18 );
		int flags = BitConverter.ToInt32( d, 20 );
		int frames = Math.Max( 1, (int)BitConverter.ToUInt16( d, 24 ) );
		int firstFrame = BitConverter.ToUInt16( d, 26 );
		int format = BitConverter.ToInt32( d, 52 );
		int mips = d[56];
		int lowFormat = BitConverter.ToInt32( d, 57 );
		int lowW = d[61], lowH = d[62];
		int depth = minor >= 2 ? Math.Max( 1, (int)BitConverter.ToUInt16( d, 63 ) ) : 1;
		var envmap = (flags & FlagEnvmap) != 0;
		var faces = envmap ? (minor < 5 && firstFrame != 0xFFFF ? 7 : 6) : 1;

		long dataStart;
		if ( minor >= 3 )
		{
			var numResources = BitConverter.ToInt32( d, 68 );
			dataStart = -1;
			for ( var i = 0; i < numResources; i++ )
			{
				var at = 80 + i * 8;
				if ( d[at] == 0x30 && d[at + 1] == 0 && d[at + 2] == 0 ) dataStart = BitConverter.ToInt32( d, at + 4 );
			}
			if ( dataStart < 0 ) throw new InvalidDataException( "VTF has no image data" );
		}
		else
		{
			dataStart = headerSize + (lowFormat == -1 || lowW == 0 ? 0 : Size( lowFormat, lowW, lowH ));
		}

		// mips are stored smallest first; the largest (mip 0) comes last
		long offset = dataStart;
		mip = Math.Clamp( mip, 0, Math.Max( 0, mips - 1 ) );
		for ( var m = mips - 1; m > mip; m-- )
		{
			int mw = Math.Max( 1, width >> m ), mh = Math.Max( 1, height >> m ), md = Math.Max( 1, depth >> m );
			offset += Size( format, mw, mh ) * frames * faces * md;
		}
		(width, height) = (Math.Max( 1, width >> mip ), Math.Max( 1, height >> mip ));
		var size = Size( format, width, height );
		offset += size * Math.Clamp( face, 0, faces - 1 );
		if ( offset + size > d.Length ) throw new InvalidDataException( "VTF is truncated" );
		return (offset, size, width, height, format, flags, envmap);
	}

	/// <summary>A texture with the copies (mips) the game has of it, untouched: smallest first, as both Source and s&box keep
	/// them. Compressed ones stay as they are, the others become RGBA8888.</summary>
	public static (string Format, int W, int H, int Mips, bool HasAlpha, byte[] Data) Raw( byte[] d )
	{
		var size = Sizes( d ) ?? throw new InvalidDataException( "Not a VTF" );
		var full = Locate( d, 0, 0 );
		var name = full.Format switch { DXT1 or DXT1_ONEBITALPHA => "dxt1", DXT3 => "dxt3", DXT5 => "dxt5", _ => "rgba" };
		var data = new MemoryStream();
		for ( var mip = size.Mips - 1; mip >= 0; mip-- )
		{
			var at = Locate( d, 0, mip );
			data.Write( name == "rgba" ? Decode( d, 0, mip ).Rgba : d.AsSpan( (int)at.Offset, (int)at.Size ) );
		}
		return (name, size.W, size.H, size.Mips, HasAlpha( full.Format, full.Flags ), data.ToArray());
	}

	static byte[] ToRgba( ReadOnlySpan<byte> s, int format, int w, int h )
	{
		var o = new byte[w * h * 4];
		switch ( format )
		{
			case DXT1: case DXT1_ONEBITALPHA: case DXT3: case DXT5: DecodeDxt( s, o, w, h, format ); return o;
		}
		var bpp = Bpp( format );
		for ( var i = 0; i < w * h; i++ )
		{
			var p = s.Slice( i * bpp, bpp );
			byte r, g, b, a = 255;
			switch ( format )
			{
				case RGBA8888: r = p[0]; g = p[1]; b = p[2]; a = p[3]; break;
				case ABGR8888: a = p[0]; b = p[1]; g = p[2]; r = p[3]; break;
				case ARGB8888: a = p[0]; r = p[1]; g = p[2]; b = p[3]; break;
				case BGRA8888: b = p[0]; g = p[1]; r = p[2]; a = p[3]; break;
				case BGRX8888: b = p[0]; g = p[1]; r = p[2]; break;
				case UVWQ8888: case UVLX8888: r = p[0]; g = p[1]; b = p[2]; a = p[3]; break;
				case RGB888: case RGB888_BLUESCREEN: r = p[0]; g = p[1]; b = p[2]; if ( format == RGB888_BLUESCREEN && r == 0 && g == 0 && b == 255 ) a = 0; break;
				case BGR888: case BGR888_BLUESCREEN: b = p[0]; g = p[1]; r = p[2]; if ( format == BGR888_BLUESCREEN && r == 0 && g == 0 && b == 255 ) a = 0; break;
				case RGB565: { var v = p[0] | p[1] << 8; r = (byte)((v & 31) * 255 / 31); g = (byte)((v >> 5 & 63) * 255 / 63); b = (byte)((v >> 11) * 255 / 31); break; }
				case BGR565: { var v = p[0] | p[1] << 8; b = (byte)((v & 31) * 255 / 31); g = (byte)((v >> 5 & 63) * 255 / 63); r = (byte)((v >> 11) * 255 / 31); break; }
				case BGRX5551: case BGRA5551: { var v = p[0] | p[1] << 8; b = (byte)((v & 31) * 255 / 31); g = (byte)((v >> 5 & 31) * 255 / 31); r = (byte)((v >> 10 & 31) * 255 / 31); if ( format == BGRA5551 ) a = (byte)((v >> 15) * 255); break; }
				case BGRA4444: { b = (byte)((p[0] & 15) * 17); g = (byte)((p[0] >> 4) * 17); r = (byte)((p[1] & 15) * 17); a = (byte)((p[1] >> 4) * 17); break; }
				case I8: case P8: r = g = b = p[0]; break;
				case A8: r = g = b = 255; a = p[0]; break;
				case IA88: r = g = b = p[0]; a = p[1]; break;
				case UV88: r = p[0]; g = p[1]; b = 255; break;
				case RGBA16161616F:
					{
						// HDR: Reinhard-free simple clamp, then sRGB-ish gamma
						static byte F( ReadOnlySpan<byte> q, int k ) => (byte)Math.Clamp( MathF.Pow( MathF.Max( 0, (float)BitConverter.ToHalf( q[(k * 2)..] ) ), 1 / 2.2f ) * 255f, 0, 255 );
						r = F( p, 0 ); g = F( p, 1 ); b = F( p, 2 ); a = 255; break;
					}
				case RGBA16161616:
					r = p[1]; g = p[3]; b = p[5]; a = p[7]; break;
				default: throw new NotSupportedException( $"VTF format {format}" );
			}
			o[i * 4] = r; o[i * 4 + 1] = g; o[i * 4 + 2] = b; o[i * 4 + 3] = a;
		}
		return o;
	}

	static void DecodeDxt( ReadOnlySpan<byte> s, byte[] o, int w, int h, int format )
	{
		var block = BlockBytes( format );
		int bw = Math.Max( 1, (w + 3) / 4 ), bh = Math.Max( 1, (h + 3) / 4 );
		Span<byte> colors = stackalloc byte[16];
		Span<byte> alphas = stackalloc byte[8];
		for ( var by = 0; by < bh; by++ )
			for ( var bx = 0; bx < bw; bx++ )
			{
				var blk = s.Slice( (by * bw + bx) * block, block );
				var colorBlock = format is DXT3 or DXT5 ? blk[8..] : blk;
				int c0 = colorBlock[0] | colorBlock[1] << 8, c1 = colorBlock[2] | colorBlock[3] << 8;
				Unpack565( c0, colors[0..] ); Unpack565( c1, colors[4..] );
				var fourColor = c0 > c1 || format is DXT3 or DXT5;
				for ( var k = 0; k < 3; k++ )
				{
					if ( fourColor )
					{
						colors[8 + k] = (byte)((2 * colors[k] + colors[4 + k]) / 3);
						colors[12 + k] = (byte)((colors[k] + 2 * colors[4 + k]) / 3);
					}
					else
					{
						colors[8 + k] = (byte)((colors[k] + colors[4 + k]) / 2);
						colors[12 + k] = 0;
					}
				}
				colors[3] = colors[7] = colors[11] = 255;
				colors[15] = (byte)(fourColor ? 255 : 0);
				var indices = (uint)(colorBlock[4] | colorBlock[5] << 8 | colorBlock[6] << 16 | colorBlock[7] << 24);

				if ( format == DXT5 )
				{
					alphas[0] = blk[0]; alphas[1] = blk[1];
					if ( alphas[0] > alphas[1] ) for ( var k = 1; k < 7; k++ ) alphas[1 + k] = (byte)(((7 - k) * alphas[0] + k * alphas[1]) / 7);
					else { for ( var k = 1; k < 5; k++ ) alphas[1 + k] = (byte)(((5 - k) * alphas[0] + k * alphas[1]) / 5); alphas[6] = 0; alphas[7] = 255; }
				}
				ulong alphaBits = 0;
				if ( format == DXT5 ) for ( var k = 0; k < 6; k++ ) alphaBits |= (ulong)blk[2 + k] << (8 * k);

				for ( var py = 0; py < 4; py++ )
					for ( var px = 0; px < 4; px++ )
					{
						int x = bx * 4 + px, y = by * 4 + py;
						if ( x >= w || y >= h ) continue;
						var idx = (int)(indices >> (2 * (py * 4 + px)) & 3);
						var dst = (y * w + x) * 4;
						o[dst] = colors[idx * 4]; o[dst + 1] = colors[idx * 4 + 1]; o[dst + 2] = colors[idx * 4 + 2]; o[dst + 3] = colors[idx * 4 + 3];
						if ( format == DXT3 )
						{
							var nibble = blk[(py * 4 + px) / 2] >> ((px & 1) * 4) & 15;
							o[dst + 3] = (byte)(nibble * 17);
						}
						else if ( format == DXT5 )
							o[dst + 3] = alphas[(int)(alphaBits >> (3 * (py * 4 + px)) & 7)];
					}
			}
	}

	static void Unpack565( int c, Span<byte> dst )
	{
		dst[0] = (byte)((c >> 11 & 31) * 255 / 31);
		dst[1] = (byte)((c >> 5 & 63) * 255 / 63);
		dst[2] = (byte)((c & 31) * 255 / 31);
	}

	/// <summary>Uncompressed 32-bit TGA, top-left origin.</summary>
	/// <summary>A texture that WriteTga wrote.</summary>
	public static Image? ReadTga( string path )
	{
		if ( !File.Exists( path ) ) return null;
		var d = File.ReadAllBytes( path );
		if ( d.Length < 18 || d[2] != 2 || d[17] >> 4 != 2 || d[16] is not (24 or 32) ) return null;
		int w = d[12] | d[13] << 8, h = d[14] | d[15] << 8, bpp = d[16] / 8;
		if ( d.Length < 18 + w * h * bpp ) return null;
		var rgba = new byte[w * h * 4];
		for ( var i = 0; i < w * h; i++ )
		{
			var s = 18 + i * bpp;
			rgba[i * 4] = d[s + 2]; rgba[i * 4 + 1] = d[s + 1]; rgba[i * 4 + 2] = d[s];
			rgba[i * 4 + 3] = bpp == 4 ? d[s + 3] : (byte)255;
		}
		return new Image( w, h, rgba, bpp == 4, false, 0 );
	}

	public static void WriteTga( string path, int w, int h, byte[] rgba, bool alpha = true )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		using var fs = new MemoryStream( 18 + w * h * (alpha ? 4 : 3) );
		var header = new byte[18];
		header[2] = 2;
		header[12] = (byte)w; header[13] = (byte)(w >> 8);
		header[14] = (byte)h; header[15] = (byte)(h >> 8);
		header[16] = (byte)(alpha ? 32 : 24);
		header[17] = (byte)((alpha ? 8 : 0) | 0x20);
		fs.Write( header );
		var bpp = alpha ? 4 : 3;
		var row = new byte[w * bpp];
		for ( var y = 0; y < h; y++ )
		{
			for ( var x = 0; x < w; x++ )
			{
				var s = (y * w + x) * 4;
				row[x * bpp] = rgba[s + 2]; row[x * bpp + 1] = rgba[s + 1]; row[x * bpp + 2] = rgba[s];
				if ( alpha ) row[x * bpp + 3] = rgba[s + 3];
			}
			fs.Write( row );
		}
		// written whole, then renamed: a convert that is stopped halfway never leaves half a texture behind
		File.WriteAllBytes( path + ".part", fs.ToArray() );
		File.Move( path + ".part", path, true );
	}
}
