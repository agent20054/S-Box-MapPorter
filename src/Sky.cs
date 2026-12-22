using System.Numerics;

namespace MapPorter;

/// <summary>
/// Turns the six faces of a Source 2D skybox into an equirectangular panorama (what s&box's sky shader takes).
/// The face layout is Source's own fixed one (R_DrawSkyBox: rt +X, lf -X, bk +Y, ft -Y, up +Z, dn -Z, each with its
/// own s/t axes), and each face's material $basetexturetransform is applied, as the engine draws it. Nothing is guessed.
/// </summary>
static class SkyStitcher
{
	/// <summary>A face image and its material's texture transform (uv' = M * uv), Source's 2x3 matrix.</summary>
	public sealed record Face( Vtf.Image Image, Matrix3x2 Transform );

	/// <param name="f">0 rt, 1 bk, 2 lf, 3 ft, 4 up, 5 dn</param>
	public static Vtf.Image Stitch( Face[] f, out string how )
	{
		how = "Source face layout" + (f.Any( x => !x.Transform.IsIdentity ) ? ", with texture transforms" : "") + $", seam error {SeamError( f ):F1}";
		int w = Math.Clamp( f[0].Image.Width * 4, 512, 4096 ), h = w / 2;
		var rgba = new byte[w * h * 4];
		Parallel.For( 0, h, y =>
		{
			var lat = MathF.PI / 2 - (y + 0.5f) / h * MathF.PI;
			for ( var x = 0; x < w; x++ )
			{
				// longitude 0 (+X) in the middle of the image, increasing to the left like a view from inside
				var lon = MathF.PI - (x + 0.5f) / w * 2 * MathF.PI;
				var d = new Vector3( MathF.Cos( lat ) * MathF.Cos( lon ), MathF.Cos( lat ) * MathF.Sin( lon ), MathF.Sin( lat ) );
				var c = Sample( f, d );
				var o = (y * w + x) * 4;
				rgba[o] = (byte)c.X; rgba[o + 1] = (byte)c.Y; rgba[o + 2] = (byte)c.Z; rgba[o + 3] = 255;
			}
		} );
		return new Vtf.Image( w, h, rgba, false, false, 0 );
	}

	/// <summary>Average colour difference just either side of the cube's edges (a check: small when the faces line up).</summary>
	static double SeamError( Face[] f )
	{
		Vector3[] dirs = [Vector3.UnitX, Vector3.UnitY, -Vector3.UnitX, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
		double total = 0; var n = 0;
		const float e = 0.004f;
		for ( var a = 0; a < 6; a++ )
			for ( var b = a + 1; b < 6; b++ )
			{
				if ( Vector3.Dot( dirs[a], dirs[b] ) != 0 ) continue;
				var edge = Vector3.Cross( dirs[a], dirs[b] );
				for ( var t = -0.9f; t <= 0.9f; t += 0.1f )
				{
					var on = dirs[a] + dirs[b] + edge * t;
					var pa = Sample( f, on + dirs[a] * e - dirs[b] * e );
					var pb = Sample( f, on + dirs[b] * e - dirs[a] * e );
					total += MathF.Abs( pa.X - pb.X ) + MathF.Abs( pa.Y - pb.Y ) + MathF.Abs( pa.Z - pb.Z ); n++;
				}
			}
		return total / n;
	}

	/// <summary>The face a direction looks at and its s, t in -1..1, as Source builds the sky box
	/// (the vertex patterns 0x503, 0x413, 0x153, 0x043, 0x205, 0x304 of right, left, back, front, top, bottom).</summary>
	static (int Face, float S, float T) Project( Vector3 d )
	{
		float ax = MathF.Abs( d.X ), ay = MathF.Abs( d.Y ), az = MathF.Abs( d.Z );
		if ( ax >= ay && ax >= az )
			return d.X > 0 ? (0, -d.Y / ax, d.Z / ax) : (2, d.Y / ax, d.Z / ax);
		if ( ay >= az )
			return d.Y > 0 ? (1, d.X / ay, d.Z / ay) : (3, -d.X / ay, d.Z / ay);
		return d.Z > 0 ? (4, -d.Y / az, -d.X / az) : (5, -d.Y / az, d.X / az);
	}

	static Vector3 Sample( Face[] f, Vector3 d )
	{
		var (k, s, t) = Project( d );
		var face = f[k];
		// texture coordinates as the engine gives the face's corners, then the material's transform
		var uv = Vector2.Transform( new Vector2( s * 0.5f + 0.5f, 0.5f - t * 0.5f ), face.Transform );
		var img = face.Image;
		// sky textures clamp at their edges: bilinear inside, the edge texel beyond
		var u = Math.Clamp( uv.X, 0.5f / img.Width, 1 - 0.5f / img.Width ) * img.Width - 0.5f;
		var v = Math.Clamp( uv.Y, 0.5f / img.Height, 1 - 0.5f / img.Height ) * img.Height - 0.5f;
		int x0 = (int)MathF.Floor( u ), y0 = (int)MathF.Floor( v );
		float fx = u - x0, fy = v - y0;
		Vector3 P( int x, int y )
		{
			x = Math.Clamp( x, 0, img.Width - 1 ); y = Math.Clamp( y, 0, img.Height - 1 );
			var o = (y * img.Width + x) * 4;
			return new Vector3( img.Rgba[o], img.Rgba[o + 1], img.Rgba[o + 2] );
		}
		return Vector3.Lerp( Vector3.Lerp( P( x0, y0 ), P( x0 + 1, y0 ), fx ), Vector3.Lerp( P( x0, y0 + 1 ), P( x0 + 1, y0 + 1 ), fx ), fy );
	}

	/// <summary>Source's $basetexturetransform ("center cx cy scale sx sy rotate r translate tx ty"):
	/// uv' = Rotate(Scale(uv - center)) + center + translate.</summary>
	public static Matrix3x2 ParseTransform( string? s )
	{
		if ( string.IsNullOrWhiteSpace( s ) ) return Matrix3x2.Identity;
		var tok = s.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		Vector2 center = new( 0.5f ), scale = Vector2.One, translate = Vector2.Zero; float rot = 0;
		float N( int i ) => i < tok.Length && float.TryParse( tok[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v ) ? v : 0;
		for ( var i = 0; i < tok.Length; i++ )
		{
			switch ( tok[i].ToLowerInvariant() )
			{
				case "center": center = new( N( i + 1 ), N( i + 2 ) ); i += 2; break;
				case "scale": scale = new( N( i + 1 ), N( i + 2 ) ); i += 2; break;
				case "rotate": rot = N( i + 1 ); i += 1; break;
				case "translate": translate = new( N( i + 1 ), N( i + 2 ) ); i += 2; break;
			}
		}
		return Matrix3x2.CreateTranslation( -center ) * Matrix3x2.CreateScale( scale ) * Matrix3x2.CreateRotation( rot * MathF.PI / 180 )
			* Matrix3x2.CreateTranslation( center + translate );
	}
}
