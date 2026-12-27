using System.Numerics;

namespace MapPorter;

/// <summary>The direct light GMod's engine adds to models at run time from the map's compiled lights (the worldlights
/// lump): vrad's leaf ambient holds only bounced light, sky ambient and faint surface lights, so a prop that isn't a
/// static prop (those have their own baked vertex lighting) is lit by the leaf ambient plus these, as in the engine.</summary>
sealed class ModelLighting
{
	readonly BspWorld world;
	readonly List<(BspWorld.WorldLight L, float Radius)> local = [];
	readonly List<BspWorld.WorldLight> suns = [];
	readonly Dictionary<(int, int, int), List<int>> cells = [];
	const float Cell = 512;
	// what the engine leaves out as too faint to matter (lightmap units)
	const float Floor = 0.002f;
	// how far a light without a set distance reaches a model (the engine's ComputeLightRadius): to where it would be this
	// faint, or this far when it doesn't fade with distance at all
	const float Faintest = 0.03f, NoFalloffRadius = 2000;

	public int LightCount => local.Count + suns.Count;

	public ModelLighting( BspWorld world, BspWorld.WorldLight[] lights, bool hdr )
	{
		this.world = world;
		foreach ( var l in lights )
		{
			var maxI = MathF.Max( l.Intensity.X, MathF.Max( l.Intensity.Y, l.Intensity.Z ) );
			if ( maxI <= 0 ) continue;
			switch ( l.Type )
			{
				case 3: suns.Add( l ); break; // emit_skylight
				case 0: // emit_surface: faint ones are already in the leaf ambient (vrad IsLeafAmbientSurfaceLight)
					if ( maxI / (512f * 512f) < 0.005f ) break;
					local.Add( (l, l.Radius > 0 ? l.Radius : MathF.Sqrt( maxI / Floor )) );
					break;
				case 1: case 2: // point, spot
				{
					var r = l.Radius;
					if ( r <= 0 )
					{
						// where 1 / (c + l d + q d^2) brings it under the least; designers halve lights for HDR, so that is halved too
						var target = l.Intensity.Length() / (hdr ? Faintest / 2 : Faintest) - l.Constant;
						r = l.Quadratic > 1e-9f ? (-l.Linear + MathF.Sqrt( l.Linear * l.Linear + 4 * l.Quadratic * MathF.Max( 0, target ) )) / (2 * l.Quadratic)
							: l.Linear > 1e-9f ? target / l.Linear : NoFalloffRadius;
					}
					local.Add( (l, Math.Clamp( r, 16, 16384 )) );
					break;
				}
			}
		}
		for ( var i = 0; i < local.Count; i++ )
		{
			var (l, r) = local[i];
			var lo = Key( l.Origin - new Vector3( r ) ); var hi = Key( l.Origin + new Vector3( r ) );
			if ( (long)(hi.Item1 - lo.Item1 + 1) * (hi.Item2 - lo.Item2 + 1) * (hi.Item3 - lo.Item3 + 1) > 4096 ) { hi = lo = (int.MinValue, 0, 0); }
			if ( lo.Item1 == int.MinValue ) { Global.Add( i ); continue; }
			for ( var x = lo.Item1; x <= hi.Item1; x++ )
				for ( var y = lo.Item2; y <= hi.Item2; y++ )
					for ( var z = lo.Item3; z <= hi.Item3; z++ )
					{
						if ( !cells.TryGetValue( (x, y, z), out var list ) ) cells[(x, y, z)] = list = [];
						list.Add( i );
					}
		}
	}

	readonly List<int> Global = [];

	/// <summary>Whether any of the lights comes near a box at all.</summary>
	public bool Reaches( Vector3 mins, Vector3 maxs ) => suns.Count > 0 || local.Any( l => Vector3.Distance( Vector3.Clamp( l.L.Origin, mins, maxs ), l.L.Origin ) <= l.Radius );

	static (int, int, int) Key( Vector3 p ) => ((int)MathF.Floor( p.X / Cell ), (int)MathF.Floor( p.Y / Cell ), (int)MathF.Floor( p.Z / Cell ));

	// s&box face order +X +Y +Z -X -Y -Z
	static readonly Vector3[] Faces = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitY, -Vector3.UnitZ];

	/// <summary>Adds the lights that reach p (not blocked by the world) to cube[at..at+6], each face by its cosine to the
	/// light, as the engine folds world lights into a model's ambient cube.</summary>
	public void AddDirect( Vector3 p, Vector3[] cube, int at )
	{
		foreach ( var (l, dir, color) in LightsAt( p ) ) Add( cube, at, dir, color );
	}

	// how many lights the engine draws a model with one by one; the rest go into its ambient cube
	const int MaxModelLights = 4;
	// twice what makes a white surface white
	const float Brightest = 2;

	/// <summary>Adds the lights of a model whose lighting origin is `origin`. The engine picks a model's lights, and tests
	/// that they aren't blocked, at that one point, but the strongest ones then light each vertex from where the vertex is:
	/// a light next to a far away "lightingorigin" hardly reaches the model itself.</summary>
	public void AddModelDirect( Vector3 origin, IReadOnlyList<(Vector3 P, Vector3 N)> vertices, Vector3[] cube )
	{
		var lights = LightsAt( origin ).OrderByDescending( x => x.Color.X * 0.299f + x.Color.Y * 0.587f + x.Color.Z * 0.114f ).ToList();
		for ( var i = 0; i < lights.Count; i++ )
		{
			var (l, dir, color) = lights[i];
			if ( i >= MaxModelLights || l.Type == 3 || vertices.Count == 0 ) { Add( cube, 0, dir, color ); continue; }
			// a vertex right at the lamp is far past white on screen; it mustn't make the whole model glow
			var most = Brightest / MathF.Max( l.Intensity.X, MathF.Max( l.Intensity.Y, l.Intensity.Z ) );
			var fit = FitCube( vertices, p =>
			{
				var (ratio, to) = Falloff( l, p.P );
				return MathF.Min( most, ratio * MathF.Max( 0, Vector3.Dot( p.N, to ) ) );
			} );
			for ( var f = 0; f < 6; f++ ) cube[f] += l.Intensity * fit[f];
		}
	}

	// evenly spread directions, to turn one light's direction into an ambient cube
	static readonly List<(Vector3 P, Vector3 N)> Around = Enumerable.Range( 0, 27 ).Where( k => k != 13 )
		.Select( k => (Vector3.Zero, Vector3.Normalize( new Vector3( k % 3 - 1, k / 3 % 3 - 1, k / 9 - 1 ) )) ).ToList();

	/// <summary>The light of a big model whose lighting origin is `origin`, on n x n x n probes over a box around it: `leaf` and
	/// the lights picked at the origin, but the strongest ones shine on each probe from where it is. The parts next to a lamp
	/// are brighter than those further off, and the sides that face away from it stay dark. Faces go six by six per probe.</summary>
	public Vector3[] ModelGrid( Vector3 origin, Vector3[] leaf, Vector3 mins, Vector3 maxs, int n )
	{
		var lights = LightsAt( origin ).OrderByDescending( x => x.Color.X * 0.299f + x.Color.Y * 0.587f + x.Color.Z * 0.114f ).ToList();
		var all = (Vector3[])leaf.Clone();
		var strong = new List<BspWorld.WorldLight>();
		for ( var i = 0; i < lights.Count; i++ )
			if ( i >= MaxModelLights || lights[i].L.Type == 3 ) Add( all, 0, lights[i].Dir, lights[i].Color ); else strong.Add( lights[i].L );
		var grid = new Vector3[n * n * n * 6];
		Parallel.For( 0, n * n * n, c =>
		{
			var p = mins + new Vector3( c % n + 0.5f, c / n % n + 0.5f, c / (n * n) + 0.5f ) / n * (maxs - mins);
			for ( var f = 0; f < 6; f++ ) grid[c * 6 + f] = all[f];
			foreach ( var l in strong )
			{
				var (ratio, dir) = Falloff( l, p );
				if ( ratio <= 0 ) continue;
				ratio = MathF.Min( ratio, Brightest / MathF.Max( l.Intensity.X, MathF.Max( l.Intensity.Y, l.Intensity.Z ) ) );
				var fit = FitCube( Around, v => MathF.Max( 0, Vector3.Dot( v.N, dir ) ) );
				for ( var f = 0; f < 6; f++ ) grid[c * 6 + f] += l.Intensity * (ratio * fit[f]);
			}
		} );
		return grid;
	}

	/// <summary>The ambient cube closest to what each vertex gets (least squares, no face below zero).</summary>
	static float[] FitCube( IReadOnlyList<(Vector3 P, Vector3 N)> vertices, Func<(Vector3 P, Vector3 N), float> light )
	{
		var ata = new float[6, 6]; var atb = new float[6];
		foreach ( var v in vertices )
		{
			var got = light( v );
			// an ambient cube lights a normal by its three nearest faces, each by the square of its share
			int fx = v.N.X >= 0 ? 0 : 3, fy = v.N.Y >= 0 ? 1 : 4, fz = v.N.Z >= 0 ? 2 : 5;
			Span<(int F, float W)> parts = [(fx, v.N.X * v.N.X), (fy, v.N.Y * v.N.Y), (fz, v.N.Z * v.N.Z)];
			foreach ( var (f, w) in parts )
			{
				atb[f] += w * got;
				foreach ( var (g, u) in parts ) ata[f, g] += w * u;
			}
		}
		var fit = new float[6];
		for ( var round = 0; round < 60; round++ )
			for ( var f = 0; f < 6; f++ )
			{
				if ( ata[f, f] < 1e-4f ) continue;
				var rest = atb[f];
				for ( var g = 0; g < 6; g++ ) if ( g != f ) rest -= ata[f, g] * fit[g];
				fit[f] = MathF.Max( 0, rest / ata[f, f] );
			}
		return fit;
	}

	/// <summary>How much of a light reaches a point by distance and cone, and the direction to it.</summary>
	public static (float Ratio, Vector3 Dir) Falloff( BspWorld.WorldLight l, Vector3 p )
	{
		var delta = l.Origin - p;
		var d2 = delta.LengthSquared();
		var d = MathF.Sqrt( d2 );
		var dir = d > 1e-3f ? delta / d : Vector3.UnitZ;
		if ( l.Type == 0 )
		{
			var cos = -Vector3.Dot( dir, l.Normal );
			return (cos <= 0.001f ? 0 : cos / MathF.Max( 1, d2 ), dir);
		}
		var ratio = 1f / MathF.Max( 1e-6f, l.Constant + l.Linear * d + l.Quadratic * MathF.Max( 1, d2 ) );
		if ( l.Type == 2 )
		{
			var dot2 = -Vector3.Dot( dir, l.Normal );
			if ( dot2 <= l.StopDot2 ) return (0, dir);
			if ( l.Exponent != 0 ) ratio *= MathF.Pow( dot2, l.Exponent );
			if ( dot2 <= l.StopDot && l.StopDot > l.StopDot2 ) ratio *= (dot2 - l.StopDot2) / (l.StopDot - l.StopDot2);
		}
		return (ratio, dir);
	}

	/// <summary>The lights that reach p, with their direction and what arrives there.</summary>
	public List<(BspWorld.WorldLight L, Vector3 Dir, Vector3 Color)> LightsAt( Vector3 p )
	{
		var found = new List<(BspWorld.WorldLight, Vector3, Vector3)>();
		p = world.OpenNear( p );
		foreach ( var s in suns )
		{
			var toSun = -Vector3.Normalize( s.Normal );
			if ( world.SeesSky( p, toSun ) ) found.Add( (s, toSun, s.Intensity) );
		}
		cells.TryGetValue( Key( p ), out var near );
		if ( near is not null ) foreach ( var i in near ) One( i );
		foreach ( var i in Global ) One( i );
		return found;

		void One( int i )
		{
			var (l, radius) = local[i];
			var d = Vector3.Distance( l.Origin, p );
			if ( d > radius ) return;
			var (ratio, dir) = Falloff( l, p );
			if ( ratio <= 0 || ratio * MathF.Max( l.Intensity.X, MathF.Max( l.Intensity.Y, l.Intensity.Z ) ) < Floor ) return;
			// blocked by the world? (stop just short of the light, which may sit against a wall)
			if ( d > 2 && world.TraceSolid( p, l.Origin - dir * 2 ) < 1 ) return;
			found.Add( (l, dir, l.Intensity * ratio) );
		}
	}

	public static void Add( Vector3[] cube, int at, Vector3 dir, Vector3 color )
	{
		for ( var f = 0; f < 6; f++ )
		{
			var t = Vector3.Dot( Faces[f], dir );
			if ( t > 0 ) cube[at + f] += color * t;
		}
	}
}
