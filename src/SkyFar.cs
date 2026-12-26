using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>
/// What stands far away in a 3D skybox and never comes closer. Source shows such a surface from the small copies (mips)
/// stored in its texture, which the game's tools average as gamma values: a black city's tiny lit windows fade away with
/// distance. s&box makes its own small copies from the full texture and averages them as light, so the same windows stay
/// several times brighter. For every surface of the skybox this works out the copy GMod shows from the nearest spot a
/// player can see it from, and gives the skybox a material made from that copy, as bright as GMod draws it.
/// </summary>
static class SkyFar
{
	/// <summary>Pixels per radian across the middle of GMod's view: 1920 pixels at its default field of view.</summary>
	const float PixelsPerRadian = 938;

	sealed class Use { public double Area, Texels; public float Near = float.MaxValue; }

	sealed record Placed( JsonObject Component, Vector3 Position, Quaternion Rotation, Vector3 Scale );

	/// <param name="near">The part of the skybox a player's view moves through (the playable map, scaled down).</param>
	public static void Apply( JsonArray roots, string assetsRoot, MaterialConverter mats, ModelConverter models, (Vector3 Min, Vector3 Max) near, Action<string> log )
	{
		var meshes = new List<Placed>(); var props = new Dictionary<string, List<Placed>>( StringComparer.Ordinal );
		foreach ( var r in roots.OfType<JsonObject>() ) Walk( r, Vector3.Zero, Quaternion.Identity, Vector3.One );
		var count = 0; var most = 0f;

		// ---- brushes: a copy per material, for its nearest face
		var brushUse = new Dictionary<string, Use>( StringComparer.Ordinal );
		foreach ( var m in meshes ) Mesh( m, brushUse );
		var brushFar = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var (vmat, use) in brushUse )
			if ( Far( vmat, use ) is { } far ) brushFar[vmat] = far;
		foreach ( var m in meshes )
			if ( m.Component["Mesh"]?["Materials"] is JsonArray list )
				for ( var i = 0; i < list.Count; i++ )
					if ( list[i]?.GetValue<string>() is { } v && brushFar.TryGetValue( v, out var far ) ) list[i] = far;

		// ---- props: a copy of the model with the far materials
		foreach ( var (vmdl, placed) in props )
		{
			var path = Path.Combine( assetsRoot, vmdl );
			var materials = models.ModelMaterials( vmdl ).Select( m => m.Vmat ).ToList();
			if ( materials.Count == 0 || Regex.Match( File.ReadAllText( path ), "filename = \"([^\"]+\\.obj)\"" ) is not { Success: true } file ) continue;
			var uses = materials.Select( _ => new Use() ).ToArray();
			var tris = Triangles( Path.Combine( assetsRoot, file.Groups[1].Value ), materials.Count );
			foreach ( var p in placed )
				foreach ( var (mat, a, b, c, uvArea) in tris )
					Add( uses[mat], At( p, a ), At( p, b ), At( p, c ), uvArea );
			var changed = false; var name = "";
			for ( var i = 0; i < materials.Count; i++ )
			{
				var far = Far( materials[i], uses[i] );
				name += "_" + (far is null ? "0" : Regex.Match( far, @"_far(\d+)\.vmat$" ).Groups[1].Value);
				if ( far is not null ) { materials[i] = far; changed = true; }
			}
			if ( !changed ) continue;
			var target = $"{vmdl[..^5]}_far{name}.vmdl";
			ModelConverter.WriteVmdl( Path.Combine( assetsRoot, target ), file.Groups[1].Value, materials, false, "default", false );
			foreach ( var p in placed ) p.Component["Model"] = target;
		}
		if ( count > 0 ) log( $"  3D skybox: {count} far away materials shown from the small copies GMod shows there (up to {most:0.0} steps smaller)" );

		string? Far( string vmat, Use use )
		{
			if ( use.Area <= 0 || use.Near <= 0 || use.Near == float.MaxValue || mats.FarSource( vmat ) is not { } size ) return null;
			// Mesh() counts texels, Triangles() parts of the texture
			var density = Math.Sqrt( Math.Abs( use.Texels ) / use.Area * (use.Texels < 0 ? (double)size.W * size.H : 1) );
			var lod = (float)Math.Log2( density * use.Near / PixelsPerRadian );
			lod = MathF.Floor( MathF.Min( lod, size.Mips - 1 ) * 4 ) / 4;
			if ( !(lod >= 1) ) return null;
			count++; most = MathF.Max( most, lod );
			return mats.GetFar( vmat, lod );
		}

		// texels < 0: a sum of parts of the texture, to be multiplied by its size
		void Add( Use use, Vector3 a, Vector3 b, Vector3 c, double uvArea )
		{
			var area = Vector3.Cross( b - a, c - a ).Length() / 2;
			if ( area <= 0 ) return;
			use.Area += area; use.Texels -= uvArea;
			use.Near = MathF.Min( use.Near, Distance( near.Min, near.Max, a, b, c ) );
		}

		void Walk( JsonObject go, Vector3 pos, Quaternion rot, Vector3 scale )
		{
			var components = go["Components"] as JsonArray ?? [];
			// what moves can come closer
			if ( components.OfType<JsonObject>().Any( c => c["__type"]!.GetValue<string>() is var t && t.StartsWith( "MpPrt" ) && t is not ("MpPrtLightmapProbe" or "MpPrtEntity") ) ) return;
			var lp = Numbers( go["Position"], 0 ); var lr = Numbers( go["Rotation"], 0 ); var ls = Numbers( go["Scale"], 1 );
			pos += Vector3.Transform( new Vector3( lp[0], lp[1], lp[2] ) * scale, rot );
			rot = Quaternion.Normalize( rot * (lr.Length == 4 ? new Quaternion( lr[0], lr[1], lr[2], lr[3] ) : Quaternion.Identity) );
			scale *= new Vector3( ls[0], ls[1], ls[2] );
			foreach ( var c in components.OfType<JsonObject>() )
			{
				var placed = new Placed( c, pos, rot, scale );
				switch ( c["__type"]!.GetValue<string>() )
				{
					case "Sandbox.MeshComponent": meshes.Add( placed ); break;
					case "Sandbox.ModelRenderer" when c["Model"]?.GetValue<string>() is { } vmdl && !vmdl.StartsWith( "models/mapporter/" )
						&& c["MaterialGroup"]?.GetValue<string>() is null or "" or "default" && c["MaterialOverride"] is null:
						if ( !props.TryGetValue( vmdl, out var l ) ) props[vmdl] = l = [];
						l.Add( placed );
						break;
				}
			}
			foreach ( var child in (go["Children"] as JsonArray ?? []).OfType<JsonObject>() ) Walk( child, pos, rot, scale );
		}

		void Mesh( Placed m, Dictionary<string, Use> uses )
		{
			if ( m.Component["Mesh"] is not JsonObject mesh || mesh["Materials"] is not JsonArray list ) return;
			var raw = new MemoryStream();
			using ( var gz = new GZipStream( new MemoryStream( Convert.FromBase64String( mesh["Topology"]!.GetValue<string>() ) ), CompressionMode.Decompress ) ) gz.CopyTo( raw );
			var ints = new int[raw.Length / 4];
			Buffer.BlockCopy( raw.ToArray(), 0, ints, 0, ints.Length * 4 );
			int verts = ints[0], edges = ints[1], faces = ints[2], edge = 3 + verts, faceEdge = edge + edges * 4;
			var points = ((JsonArray)mesh["Positions"]!).Select( p => { var n = Numbers( p, 0 ); return At( m, new Vector3( n[0], n[1], n[2] ) ); } ).ToArray();
			var scales = (JsonArray)mesh["TextureScale"]!; var index = (JsonArray)mesh["MaterialIndex"]!;
			for ( var f = 0; f < faces; f++ )
			{
				var vmat = list[index[f]!.GetValue<int>()]!.GetValue<string>();
				if ( vmat.StartsWith( "materials/tools/" ) ) continue;
				if ( !uses.TryGetValue( vmat, out var use ) ) uses[vmat] = use = new Use();
				var corners = new List<Vector3>();
				for ( int first = ints[faceEdge + f], h = first, guard = 0; guard < 512; guard++ )
				{
					corners.Add( points[ints[edge + h * 4]] );
					h = ints[edge + h * 4 + 2];
					if ( h == first ) break;
				}
				var s = Numbers( scales[f], 1 );
				for ( var i = 1; i + 1 < corners.Count; i++ )
				{
					var area = Vector3.Cross( corners[i] - corners[0], corners[i + 1] - corners[0] ).Length() / 2;
					if ( area <= 0 ) continue;
					use.Area += area; use.Texels += area / Math.Max( 1e-6, Math.Abs( s[0] * s[1] ) );
					use.Near = MathF.Min( use.Near, Distance( near.Min, near.Max, corners[0], corners[i], corners[i + 1] ) );
				}
			}
		}
	}

	static Vector3 At( Placed p, Vector3 v ) => p.Position + Vector3.Transform( v * p.Scale, p.Rotation );

	static float[] Numbers( JsonNode? n, float fallback )
	{
		if ( n is null ) return [fallback, fallback, fallback];
		var r = n.GetValue<string>().Split( ',' ).Select( x => float.Parse( x, CultureInfo.InvariantCulture ) ).ToArray();
		return r.Length == 1 ? [r[0], r[0], r[0]] : r;
	}

	/// <summary>The triangles of a model file MapPorter wrote, with the part of the texture each covers.</summary>
	static List<(int Material, Vector3 A, Vector3 B, Vector3 C, double UvArea)> Triangles( string obj, int materials )
	{
		var v = new List<Vector3>(); var vt = new List<Vector2>(); var r = new List<(int, Vector3, Vector3, Vector3, double)>();
		if ( !File.Exists( obj ) ) return r;
		var mat = 0;
		float N( string s ) => float.Parse( s, CultureInfo.InvariantCulture );
		foreach ( var line in File.ReadLines( obj ) )
		{
			var t = line.Split( ' ' );
			if ( t[0] == "v" ) v.Add( new Vector3( N( t[3] ), N( t[1] ), N( t[2] ) ) );
			else if ( t[0] == "vt" ) vt.Add( new Vector2( N( t[1] ), N( t[2] ) ) );
			else if ( t[0] == "usemtl" ) mat = int.TryParse( t[1].Replace( "mat", "" ), out var m ) ? Math.Clamp( m, 0, materials - 1 ) : 0;
			else if ( t[0] == "f" )
			{
				var k = t.Skip( 1 ).Take( 3 ).Select( x => x.Split( '/' ) ).Select( x => (V: int.Parse( x[0] ) - 1, T: int.Parse( x[1] ) - 1) ).ToArray();
				Vector2 e = vt[k[1].T] - vt[k[0].T], g = vt[k[2].T] - vt[k[0].T];
				r.Add( (mat, v[k[0].V], v[k[1].V], v[k[2].V], Math.Abs( e.X * g.Y - e.Y * g.X ) / 2) );
			}
		}
		return r;
	}

	/// <summary>How far a triangle is from a box: going back and forth between the two, each time to the closest point.</summary>
	static float Distance( Vector3 min, Vector3 max, Vector3 a, Vector3 b, Vector3 c )
	{
		var p = Vector3.Clamp( (a + b + c) / 3, min, max );
		var q = p;
		for ( var i = 0; i < 12; i++ )
		{
			q = Closest( p, a, b, c );
			var next = Vector3.Clamp( q, min, max );
			if ( Vector3.DistanceSquared( next, p ) < 0.01f ) break;
			p = next;
		}
		return Vector3.Distance( p, q );
	}

	/// <summary>The point of a triangle closest to p.</summary>
	static Vector3 Closest( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
	{
		Vector3 ab = b - a, ac = c - a, ap = p - a;
		float d1 = Vector3.Dot( ab, ap ), d2 = Vector3.Dot( ac, ap );
		if ( d1 <= 0 && d2 <= 0 ) return a;
		var bp = p - b; float d3 = Vector3.Dot( ab, bp ), d4 = Vector3.Dot( ac, bp );
		if ( d3 >= 0 && d4 <= d3 ) return b;
		var vc = d1 * d4 - d3 * d2;
		if ( vc <= 0 && d1 >= 0 && d3 <= 0 ) return a + ab * (d1 / (d1 - d3));
		var cp = p - c; float d5 = Vector3.Dot( ab, cp ), d6 = Vector3.Dot( ac, cp );
		if ( d6 >= 0 && d5 <= d6 ) return c;
		var vb = d5 * d2 - d1 * d6;
		if ( vb <= 0 && d2 >= 0 && d6 <= 0 ) return a + ac * (d2 / (d2 - d6));
		var va = d3 * d6 - d5 * d4;
		if ( va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0 ) return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));
		var denom = 1 / (va + vb + vc);
		return a + ab * (vb * denom) + ac * (vc * denom);
	}
}
