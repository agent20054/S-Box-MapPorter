using System.Text;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MapPorter;

/// <summary>Converts a scanned BSP into a native s&box scene plus its materials and textures.</summary>
static class Baker
{
	static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
	static string F( float v ) => (MathF.Abs( v ) < 1e-6f ? 0 : v).ToString( "0.######", Inv );
	static string V3( Vector3 v ) => $"{F( v.X )},{F( v.Y )},{F( v.Z )}";
	static string Q( Quaternion q ) => $"{F( q.X )},{F( q.Y )},{F( q.Z )},{F( q.W )}";

	/// <summary>Source's AngleQuaternion (pitch, yaw, roll in degrees).</summary>
	static Quaternion FromAngles( float pitch, float yaw, float roll )
	{
		float d = MathF.PI / 360f;
		float sp = MathF.Sin( pitch * d ), cp = MathF.Cos( pitch * d ), sy = MathF.Sin( yaw * d ), cy = MathF.Cos( yaw * d ), sr = MathF.Sin( roll * d ), cr = MathF.Cos( roll * d );
		return new Quaternion( sr * cp * cy - cr * sp * sy, cr * sp * cy + sr * cp * sy, cr * cp * sy - sr * sp * cy, cr * cp * cy + sr * sp * sy );
	}

	static Vector3 ParseVec( string? s )
	{
		if ( s is null ) return default;
		var p = s.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).Select( x => float.TryParse( x, Inv, out var f ) ? f : 0 ).ToArray();
		return p.Length >= 3 ? new Vector3( p[0], p[1], p[2] ) : default;
	}

	/// <summary>A copied object tree with fresh ids, so it can live in another scene.</summary>
	static JsonNode NewGuids( JsonNode n )
	{
		if ( n is JsonObject o )
		{
			if ( o.ContainsKey( "__guid" ) ) o["__guid"] = Guid.NewGuid().ToString();
			foreach ( var kv in o.ToList() ) if ( kv.Value is JsonObject or JsonArray ) NewGuids( kv.Value! );
		}
		else if ( n is JsonArray a ) foreach ( var x in a ) if ( x is not null ) NewGuids( x );
		return n;
	}

	static JsonObject GameObject( string name, Vector3 pos, Quaternion rot, string tags = "" ) => new()
	{
		["__guid"] = Guid.NewGuid().ToString(),
		["Flags"] = 0,
		["Name"] = name,
		["Position"] = V3( pos ),
		["Rotation"] = Q( rot ),
		["Scale"] = "1,1,1",
		["Tags"] = tags,
		["Enabled"] = true,
		["NetworkMode"] = 2,
		["Components"] = new JsonArray(),
		["Children"] = new JsonArray(),
	};

	static readonly float SkyNearSolid = float.TryParse( Environment.GetEnvironmentVariable( "MP_SKY_NEAR" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var nsv ) ? nsv : 32;

	internal static JsonObject Component( string type, params (string Key, JsonNode? Value)[] props )
	{
		var c = new JsonObject { ["__type"] = type, ["__guid"] = Guid.NewGuid().ToString(), ["__enabled"] = true };
		foreach ( var (k, v) in props ) if ( v is not null ) c[k] = v;
		return c;
	}

	/// <summary>An image file as an embedded s&box texture (the form a sprite frame or line texture takes).</summary>
	static JsonObject TextureJson( string png ) => new()
	{
		["$compiler"] = "texture", ["$source"] = "imagefile",
		["data"] = new JsonObject { ["FilePath"] = png, ["MaxSize"] = 4096 }, ["compiled"] = null
	};

	/// <summary>A one-frame embedded sprite showing an image file.</summary>
	/// <summary>A particle's value over its life, from a function of how much of it has passed.</summary>
	static JsonNode OverLife( Func<float, float> at, float top ) => new JsonObject { ["Type"] = "Curve", ["Evaluation"] = "Life", ["CurveA"] = new JsonObject { ["rangey"] = $"0,{F( top )}",
		["frames"] = new JsonArray( Enumerable.Range( 0, 9 ).Select( i => (JsonNode)new JsonObject { ["x"] = i / 8f, ["y"] = at( i / 8f ) / top, ["in"] = 0, ["out"] = 0, ["mode"] = "Linear" } ).ToArray() ) } };

	static JsonObject SpriteJson( string png ) => new()
	{
		["$compiler"] = "embed", ["$source"] = null,
		["data"] = new JsonObject
		{
			["Animations"] = new JsonArray( new JsonObject
			{
				["Name"] = "Default", ["FrameRate"] = 15, ["Origin"] = "0.5,0.5", ["LoopMode"] = "Loop",
				["Frames"] = new JsonArray( new JsonObject { ["Texture"] = TextureJson( png ), ["BroadcastMessages"] = new JsonArray() } )
			} ),
			["__references"] = null
		},
		["compiled"] = null
	};

	static void AddComponent( JsonObject go, JsonObject comp ) => ((JsonArray)go["Components"]!).Add( (JsonNode)comp );
	static void AddChild( JsonObject parent, JsonObject child ) => ((JsonArray)parent["Children"]!).Add( (JsonNode)child );

	public sealed class Options
	{
		public bool FlipNormalGreen = true;
		/// <summary>Light the world from the lightmaps baked into the .bsp (GMod's own lighting) instead of an s&box bake.</summary>
		public bool GmodLighting = true;
		/// <summary>Apply the map's color_correction entities, as GMod does with its Color Correction video setting on.</summary>
		public bool ColorCorrection = true;
		/// <summary>s&box's install folder, to find the lightmap layout the editor saved for this map.</summary>
		public string? SboxDir;
		/// <summary>The lightmap layout file the editor saved, when given directly.</summary>
		public string? LightmapUvs;
	}

	// meshes that get GMod's baked lighting, collected while the world is built
	static List<LightmapMesh>? lightmapMeshes;

	/// <summary>Draws the map with GMod's own light, when it has any.</summary>
	static GmodDraw? gmod;

	static void AddComponents( JsonObject go, IEnumerable<JsonObject> comps ) { foreach ( var c in comps ) AddComponent( go, c ); }

	/// <summary>An object at `at` that draws faces of the map in GMod's light, or null when none of them is drawn.</summary>
	static JsonObject? GmodFaces( string name, IEnumerable<Poly> polys, Vector3 at, string renderType = "On" )
	{
		var mesh = gmod!.Faces( polys, at );
		if ( mesh < 0 ) return null;
		var go = GameObject( name, at, Quaternion.Identity );
		AddComponents( go, gmod.World( mesh, at, renderType ) );
		return go;
	}
	static string assetsDir = "";

	public static void Bake( ScanResult scan, string projectRoot, Action<string> w, Options opt )
	{
		var bsp = scan.Bsp;
		var world = new BspWorld( bsp );
		var assets = Path.Combine( projectRoot, "Assets" );
		assetsDir = assets;
		var mats = new MaterialConverter( scan, assets, w ) { FlipNormalGreen = opt.FlipNormalGreen };
		// the map's env_cubemaps (vbsp packs them as materials/maps/<map>/c<x>_<y>_<z>.vtf): what shiny surfaces reflect,
		// folded into those materials' colour. Brushes name theirs; a model reflects the one nearest it
		var cubemaps = new List<(Vector3 Pos, Vector3 Avg, Vector3[]? Sides, int Area, Vector3 Squares)>();
		{
			using var pak = bsp.Pak();
			var envSum = Vector3.Zero; var envN = 0;
			if ( pak is not null )
				foreach ( var en in pak.Entries )
				{
					var nm = en.FullName.Replace( '\\', '/' ).ToLowerInvariant();
					var cm = System.Text.RegularExpressions.Regex.Match( nm, @"^materials/maps/[^/]+/c(-?\d+)_(-?\d+)_(-?\d+)\.vtf$" );
					if ( !cm.Success ) continue;
					using var st = en.Open(); using var ms = new MemoryStream(); st.CopyTo( ms );
					var cubeData = ms.ToArray();
					if ( Vtf.CubeAverage( cubeData ) is not { } avg ) continue;
					var pos = new Vector3( int.Parse( cm.Groups[1].Value ), int.Parse( cm.Groups[2].Value ), int.Parse( cm.Groups[3].Value ) );
					cubemaps.Add( (pos, avg, Vtf.CubeSides( cubeData ), world.AreaAt( pos ), Vtf.CubeSquares( cubeData )) );
					envSum += avg; envN++;
				}
			if ( envN > 0 ) { mats.EnvAverage = envSum / envN; mats.EnvSquares = cubemaps.Aggregate( Vector3.Zero, ( t, c ) => t + c.Avg * c.Avg * c.Squares ) / envN / Vector3.Max( mats.EnvAverage * mats.EnvAverage, new Vector3( 1e-6f ) ); w( $"  cubemaps: {envN}, average {mats.EnvAverage.X:0.###} {mats.EnvAverage.Y:0.###} {mats.EnvAverage.Z:0.###} (folded into shiny materials)" ); }
		}
		var models = new ModelConverter( scan, assets, mats, w );
		var envGroups = new Dictionary<string, Dictionary<string, List<(string From, string To)>>>( StringComparer.Ordinal );
		var envMats = new Dictionary<string, List<(string Vmat, string Source)>>( StringComparer.Ordinal );
		// the material group of a model's copy whose shiny materials reflect the env_cubemap nearest `at`, as the engine
		// picks one per model; null when the model has no env_cubemap material
		// a model's lighting origin: its illumination position in the world
		Vector3 IllumAt( string mdl, Vector3 o, Quaternion r, float sc ) => models.Bounds( mdl ) is { } b ? o + Vector3.Transform( b.Illum * sc, r ) : o;
		// `facing`: for a piece of a model that faces one way, what is reflected there (the cubemap seen from that side)
		string? EnvGroup( string vmdl, Vector3 at, Vector3? facing = null )
		{
			if ( cubemaps.Count == 0 ) return null;
			if ( !envMats.TryGetValue( vmdl, out var mm ) )
				envMats[vmdl] = mm = models.ModelMaterials( vmdl ).Where( m => mats.UsesEnvCubemap( m.Source ) ).ToList();
			if ( mm.Count == 0 ) return null;
			// the nearest one the model can see (not one behind a wall); its lighting origin may sit inside the wall it's
			// mounted on, so start from open space next to it
			at = world.OpenNear( at );
			var order = Enumerable.Range( 0, cubemaps.Count ).OrderBy( i => Vector3.DistanceSquared( cubemaps[i].Pos, at ) ).Take( 24 ).ToList();
			var best = order[0];
			foreach ( var i in order )
				if ( world.TraceSolid( at, cubemaps[i].Pos ) >= 1 ) { best = i; break; }
			var env = facing is { } fd && cubemaps[best].Sides is { } sides ? Reflected( sides, fd ) : cubemaps[best].Avg;
			var q = MaterialConverter.QuantizeEnv( env );
			var key = MaterialConverter.EnvKey( q );
			var name = "cm_" + key;
			if ( !envGroups.TryGetValue( vmdl, out var g ) ) envGroups[vmdl] = g = new( StringComparer.Ordinal );
			if ( Environment.GetEnvironmentVariable( "MP_LIGHTORIGIN" ) is not null && facing is not null ) w( $"    {Path.GetFileName( vmdl )} at {at} facing {facing} reflects the cubemap at {cubemaps[best].Pos}: {key}" );
			if ( !g.ContainsKey( name ) ) g[name] = mm.Select( m => (m.Vmat, mats.GetWithEnv( m.Source, q, key, cubemaps[best].Squares )) ).ToList();
			return name;
		}
		// what a flat surface facing n shows of a cubemap, seen from all around: the side in front fills 55% of its view, the
		// four around it 11% each
		static Vector3 Reflected( Vector3[] sides, Vector3 n )
		{
			var sum = Vector3.Zero;
			for ( var ax = 0; ax < 3; ax++ )
			{
				var front = ax * 2 + (n[ax] >= 0 ? 0 : 1);
				var seen = sides[front] * 0.5544f;
				for ( var s = 0; s < 6; s++ ) if ( s / 2 != ax ) seen += sides[s] * 0.1114f;
				sum += seen * (n[ax] * n[ax]);
			}
			return sum / MathF.Max( 1e-6f, n.LengthSquared() );
		}
		var sounds = new SoundConverter( scan, assets, w ) { MapName = scan.Bsp.Name };
		var propCount = 0;
		var ents = bsp.Entities();
		// lua_run entities: the inputs their code sends become ordinary outputs
		string? Lua( string file )
		{
			var rel = Paths.Norm( "lua/" + file );
			var beside = Path.GetFullPath( Path.Combine( Path.GetDirectoryName( Path.GetFullPath( bsp.Path ) ) ?? ".", "..", rel ) );
			if ( File.Exists( beside ) ) return File.ReadAllText( beside );
			return scan.Read( rel ) is { } d ? Encoding.UTF8.GetString( d ) : null;
		}
		var luaInputs = LuaInputs.Resolve( ents, Lua );
		var roots = new JsonArray();
		WriteRuntimeCode( projectRoot, w );
		var gmLight = opt.GmodLighting ? new GmodLighting( bsp, world ) : null;
		// where s&box looks up the light of each moving object (its box's centre), kept clear of the props' own light volumes
		var moverCentres = new List<Vector3>();
		// doors and buttons that take their own lightmap along
		var bakedMovers = new List<BakedMover>();
		// room thresholds: doors, lifts and areaportals, where a fine probe volume goes
		var thresholdBoxes = new List<(Vector3 Mins, Vector3 Maxs, string Class)>();
		lightmapMeshes = gmLight is { HasData: true } ? [] : null;
		gmod = gmLight is { HasData: true } ? new GmodDraw( bsp, world, gmLight, mats, scan.Read, assets ) : null;
		mats.WorldInGmodLight = gmod is not null;

		// ---- 3D skybox: everything in the sky_camera's area is drawn scaled up around the map
		var skyCam = ents.FirstOrDefault( e => e.TryGetValue( "classname", out var c ) && c.Count > 0 && c[0] == "sky_camera" );
		var skyArea = -1; var skyScale = 16f; var camOrigin = Vector3.Zero;
		if ( skyCam is not null )
		{
			camOrigin = ParseVec( skyCam.TryGetValue( "origin", out var o ) ? o[0] : null );
			if ( skyCam.TryGetValue( "scale", out var sc ) && float.TryParse( sc[0], Inv, out var scv ) && scv > 0 ) skyScale = scv;
			skyArea = world.AreaAt( camOrigin );
		}
		var skyBrushes = skyArea > 0 ? world.AreaBrushes( skyArea ) : [];
		var sky3d = GameObject( "3D Skybox", -camOrigin * skyScale, Quaternion.Identity, "skybox" );
		sky3d["Scale"] = $"{F( skyScale )},{F( skyScale )},{F( skyScale )}";
		bool InSky( Vector3 p ) => skyArea > 0 && world.AreaAt( p ) == skyArea;
		// Source draws the 3D skybox behind the whole world, so skybox geometry that lands inside the playable map once
		// scaled up (a miniature of the map itself, seen only from afar) never shows there. s&box draws it in the world,
		// where it would cover doorways and fight with the real walls: leave out what faces into the map's open space.
		var skyHiddenCount = 0;
		// GMod draws the 3D skybox behind everything, seen only through sky faces. Scaled up into the world, a skybox piece
		// that lands in open map space (not outside the map, not in the skybox's own room) is left out: there it would
		// cover or fight with the real map (the skybox holds a miniature copy of the base).
		var skyStats = new int[4];
		bool SkyPointHidden( Vector3 wp )
		{
			var a = world.AreaAt( wp );
			if ( a < 0 || a == skyArea ) { skyStats[0]++; return false; }
			skyStats[1]++;
			return true;
		}
		// the skybox is its own scene drawn behind the world (s&box's Skybox3D, like Source's skybox pass): nothing is cut
		bool SkyHidden( Vector3 skyPoint, Vector3 normal ) => false;

		// the parts of a skybox model that land inside the playable map once scaled up are cut away, as its surfaces are:
		// GMod draws the skybox behind everything, so they never show inside a room, but s&box draws them in the world.
		// Returns the model to use: a cut copy, the original (nothing to cut), or "" when nothing is left.
		var skyCut = 0; var skyCutTris = 0;
		string SkyModel( string vmdl, Vector3 o, Quaternion r, float sc, string mdl, int skin ) => vmdl;

		// Source draws a model only where its own spot is potentially visible (the PVS vvis computed): a huge model such as a
		// sky dome that passes through a closed room never shows there in GMod. Its parts in clusters its spot can't
		// see are cut away. Cheap test first: a grid of points through the model's bounds.
		var pvsCut = 0; var pvsCutTris = 0;
		// Source hides an entity from players whose area its own areas don't connect to (MpPrtVisibility at run time): no cutting
		string PvsModel( string vmdl, Vector3 o, Quaternion r, float sc, string mdl, int skin ) => vmdl;


		// ---- world geometry: one object per brush, grouped
		var worldGo = GameObject( "World", Vector3.Zero, Quaternion.Identity );
		var worldBrushes = world.ModelBrushes( 0 );
		var brushCount = 0;
		var dispSides = world.DispInfos.Select( d =>
		{
			var f = world.Faces[d.MapFace];
			var pts = world.FaceVertices( d.MapFace );
			var min = pts.Aggregate( Vector3.Min ) - new Vector3( 1 ); var max = pts.Aggregate( Vector3.Max ) + new Vector3( 1 );
			return (Plane: f.Plane, Box: new Box( min, max ));
		} ).ToList();
		var passable = new Dictionary<int, int>();
		foreach ( var bi in worldBrushes )
		{
			var b = world.Brushes[bi];
			if ( (b.Contents & BspWorld.CONTENTS_AREAPORTAL) != 0 ) continue;
			// not solid in GMod either
			if ( (b.Contents & (BspWorld.StopsBodies | BspWorld.CONTENTS_WATER | BspWorld.CONTENTS_SLIME)) == 0 ) { passable[b.Contents] = passable.GetValueOrDefault( b.Contents ) + 1; continue; }
			var polys = BrushGeometry.Brush( world, bi, s => !MaterialConverter.IsSkippedFace( world.MaterialOf( world.BrushSides[s].TexInfo ) ) );
			// the brush side a displacement was made from is replaced by the displacement mesh
			polys.RemoveAll( p => p.PlaneIndex >= 0 && dispSides.Any( d => SamePlane( world.Planes[d.Plane], world.Planes[p.PlaneIndex] ) && d.Box.Contains( p.Center ) ) );
			if ( polys.Count == 0 ) continue;
			var inSky = skyBrushes.Contains( bi );
			if ( inSky || (b.Contents & (BspWorld.CONTENTS_WATER | BspWorld.CONTENTS_SLIME)) != 0 ) continue; // no collision needed: water, slime and the 3D skybox
			// an NPC clip stops NPCs and lets players through: a hole in the navigation mesh does that
			if ( (b.Contents & BspWorld.StopsBodies) == BspWorld.CONTENTS_MONSTERCLIP )
			{
				var corners = polys.SelectMany( p => p.Points ).ToList();
				Vector3 lo = corners.Aggregate( Vector3.Min ), hi = corners.Aggregate( Vector3.Max ), mid = (lo + hi) / 2;
				var clip = GameObject( $"npc_clip_{bi}", mid, Quaternion.Identity );
				AddComponent( clip, Component( "Sandbox.NavMeshArea", ("IsBlocker", true), ("SceneVolume", new JsonObject { ["Type"] = "Box", ["Box"] = new JsonObject { ["Mins"] = V3( lo - mid ), ["Maxs"] = V3( hi - mid ) } }) ) );
				AddChild( worldGo, clip );
				continue;
			}
			// brushes overlap where the mapper let them; the game draws the compiled faces below, so brushes are only collision
			// solid brushes also cast the shadows, as they block light in GMod's lighting compile; glass and grates don't
			var opaque = (b.Contents & BspWorld.CONTENTS_SOLID) != 0 && (b.Contents & (BspWorld.CONTENTS_WINDOW | BspWorld.CONTENTS_GRATE)) == 0
				&& polys.All( p =>
				{
					var vm = mats.Get( p.Material );
					// sky shells and invisible tool brushes don't block light; nodraw and black sides do
					if ( vm.StartsWith( "materials/tools/" ) ) return vm is "materials/tools/toolsnodraw.vmat" or "materials/tools/toolsblack.vmat" or "materials/tools/toolsblocklight.vmat";
					return !mats.IsSeeThrough( vm );
				} );
			var go = BrushObject( $"brush_{bi}", polys, mats, false, collisionOnly: true, castShadows: opaque && lightmapMeshes is null );
			if ( go is null ) continue;
			// what stops players but not rain: clip brushes, and the sky that rain falls from
			if ( (b.Contents & BspWorld.CONTENTS_PLAYERCLIP) != 0 && (b.Contents & (BspWorld.CONTENTS_SOLID | BspWorld.CONTENTS_WINDOW | BspWorld.CONTENTS_GRATE)) == 0 ) go["Tags"] = "clip_brush";
			else if ( Enumerable.Range( b.FirstSide, b.NumSides ).Any( s => world.BrushSides[s].TexInfo is >= 0 and var ti && ti < world.TexInfos.Length && (world.TexInfos[ti].Flags & (BspWorld.SURF_SKY | BspWorld.SURF_SKY2D)) != 0 ) ) go["Tags"] = "sky_brush";
			AddChild( worldGo, go );
			brushCount++;
		}
		if ( passable.Count > 0 ) w( $"  {passable.Values.Sum()} brushes left out that nothing collides with ({string.Join( ", ", passable.Select( x => $"contents 0x{x.Key:x} x{x.Value}" ))})" );
		roots.Add( (JsonNode)worldGo );

		// ---- water: every water brush becomes s&box's own water (WaterBody), with the brush's top as its level
		var waterGo = GameObject( "Water", Vector3.Zero, Quaternion.Identity );
		var waterLevels = new List<(float Z, Vector3 Mins, Vector3 Maxs)>();
		int waterBodies = 0, waterTriggers = 0, waterOdd = 0;
		foreach ( var bi in worldBrushes )
		{
			var b = world.Brushes[bi];
			if ( (b.Contents & (BspWorld.CONTENTS_WATER | BspWorld.CONTENTS_SLIME)) == 0 ) continue;
			var sides = BrushGeometry.Brush( world, bi, _ => true );
			var top = sides.FirstOrDefault( p => p.PlaneIndex >= 0 && world.Planes[p.PlaneIndex].Normal.Z > 0.999f );
			if ( top is null || top.Points.Count < 3 ) { waterOdd++; continue; }
			var level = top.Points[0].Z;
			var depth = MathF.Max( 1, level - sides.SelectMany( p => p.Points ).Min( p => p.Z ) );
			var inSky = skyBrushes.Contains( bi );
			var tile = MathF.Max( 1, top.Scale.X * top.TexWidth );
			var look = mats.WaterSurface( top.Material, tile, gmLight?.Hdr ?? false );
			if ( look is not null )
				waterLevels.Add( (level, top.Points.Aggregate( Vector3.Min ), top.Points.Aggregate( Vector3.Max )) );
			foreach ( var (centre, size, yaw) in LevelRectangles( top.Points ) )
			{
				var go = GameObject( $"water_{bi}", centre, FromAngles( 0, yaw, 0 ), look is null ? "water" : "" );
				if ( look is not null )
				{
					AddComponent( go, Component( "Sandbox.WaterBody", ("Size", $"{F( size.X )},{F( size.Y )}"), ("Depth", depth), ("Material", look.Vmat), ("Ocean", false), ("Waves", false),
						("Reflections", "ScreenSpace"), ("ReflectionEnvironment", "Sky"), ("Underwater", !inSky),
						("UnderwaterFogNearDistance", look.FogStart), ("UnderwaterFogAttenuationDistance", MathF.Max( 1, (look.FogEnd - look.FogStart) * 0.63f )) ) );
					waterBodies++;
				}
				else if ( !inSky )
				{
					// slime and the like keep their own opaque surface; players swim in anything tagged water
					AddComponent( go, Component( "Sandbox.BoxCollider", ("Center", $"0,0,{F( -depth / 2 )}"), ("Scale", $"{F( size.X )},{F( size.Y )},{F( depth )}"), ("IsTrigger", true), ("Static", true) ) );
					waterTriggers++;
				}
				else continue;
				AddChild( inSky ? sky3d : waterGo, go );
			}
		}
		if ( waterBodies + waterTriggers + waterOdd > 0 )
		{
			w( $"  water: {waterBodies} levels of s&box water" + (waterTriggers > 0 ? $", {waterTriggers} pools you can swim in with their own surface" : "") + (waterOdd > 0 ? $", {waterOdd} without a flat top left out" : "") );
			roots.Add( (JsonNode)waterGo );
		}
		// the level's own compiled faces, top and underside, are replaced by the water
		bool IsReplacedWater( Poly p, Vector3 normal )
		{
			if ( waterLevels.Count == 0 || MathF.Abs( normal.Z ) < 0.999f ) return false;
			var c = p.Center;
			return waterLevels.Any( l => MathF.Abs( c.Z - l.Z ) < 0.5f && c.X >= l.Mins.X - 1 && c.X <= l.Maxs.X + 1 && c.Y >= l.Mins.Y - 1 && c.Y <= l.Maxs.Y + 1 )
				&& mats.IsWaterLevel( p.Material );
		}

		// ---- what the game draws of the world: the compiled faces, already cut where brushes overlap
		var drawGo = GameObject( "World Faces", Vector3.Zero, Quaternion.Identity );
		const float Chunk = 1024;
		// a piece never mixes vis areas, so that a closed room's walls can stay undrawn from outside (see Map Visibility)
		var chunks = new Dictionary<(bool Sky, int X, int Y, int Z, int Area), List<Poly>>();
		// each piece of the world and the vis clusters it is in: the engine only draws what the camera's cluster can see
		var drawnParts = new List<(string Name, IEnumerable<int> Clusters)>();
		var wm = world.Models[0];
		// what the bake has to light: the playable world, never the 3D skybox (16x scaled, it would stretch the probe grid over the whole skybox)
		var playMin = new Vector3( float.MaxValue ); var playMax = new Vector3( float.MinValue );
		void Grow( IEnumerable<Vector3> pts ) { foreach ( var q in pts ) { playMin = Vector3.Min( playMin, q ); playMax = Vector3.Max( playMax, q ); } }
		static Vector3 Newell( List<Vector3> pts )
		{
			var n = Vector3.Zero;
			for ( var i = 0; i < pts.Count; i++ ) { var a = pts[i]; var b = pts[(i + 1) % pts.Count]; n += new Vector3( (a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y) ); }
			return n;
		}
		// wind faces the same way the brush builder winds its polygons
		var brushWinding = 1f;
		foreach ( var bi in worldBrushes )
		{
			var bp = BrushGeometry.Brush( world, bi, _ => true ).FirstOrDefault( q => q.PlaneIndex >= 0 && q.Points.Count >= 3 );
			if ( bp is null ) continue;
			brushWinding = MathF.Sign( Vector3.Dot( Newell( bp.Points ), world.Planes[bp.PlaneIndex].Normal ) );
			break;
		}
		for ( var fi = wm.FirstFace; fi < wm.FirstFace + wm.NumFaces && fi < world.Faces.Length; fi++ )
		{
			var face = world.Faces[fi];
			if ( face.DispInfo >= 0 ) continue;
			if ( MaterialConverter.IsSkippedFace( world.MaterialOf( face.TexInfo ) ) ) continue;
			var pts = world.FaceVertices( fi );
			if ( pts.Count < 3 ) continue;
			// the face's plane already points out of its front ("side" only records that it is the flipped plane of a pair)
			var faceNormal = world.Planes[face.Plane].Normal;
			if ( MathF.Sign( Vector3.Dot( Newell( pts ), faceNormal ) ) != brushWinding ) pts.Reverse();
			var poly = BrushGeometry.MakePoly( world, face.TexInfo, pts );
			poly.PlaneIndex = face.Plane;
			poly.LightFace = fi;
			if ( IsReplacedWater( poly, faceNormal ) ) continue;
			if ( Invisible( mats.Get( poly.Material ) ) ) continue;
			var c = poly.Center;
			var sky = InSky( c + world.Planes[face.Plane].Normal * 2 ) || InSky( c - world.Planes[face.Plane].Normal * 2 );
			if ( sky && SkyHidden( c, world.Planes[face.Plane].Normal ) ) continue;
			var key = (sky, (int)MathF.Floor( c.X / Chunk ), (int)MathF.Floor( c.Y / Chunk ), (int)MathF.Floor( c.Z / Chunk ), sky ? 0 : world.FaceArea( fi ));
			if ( !sky ) Grow( poly.Points );
			if ( !chunks.TryGetValue( key, out var list ) ) chunks[key] = list = [];
			list.Add( poly );
		}
		foreach ( var (key, list) in chunks )
		{
			var mb = new MeshBuilder { Separate = true, Triangulate = lightmapMeshes is not null };
			foreach ( var p in list ) mb.Add( p );
			if ( mb.IsEmpty ) continue;
			var center = mb.Center();
			center = new Vector3( MathF.Round( center.X ), MathF.Round( center.Y ), MathF.Round( center.Z ) );
			var chunkName = key.Sky ? $"faces_{key.X}_{key.Y}_{key.Z}" : $"faces_{key.X}_{key.Y}_{key.Z}_area{key.Area}";
			// (a face in no leaf can't be judged: its piece is always drawn)
			if ( !key.Sky && list.All( p => world.FaceClusters( p.LightFace ).Any() ) ) drawnParts.Add( (chunkName, list.SelectMany( p => world.FaceClusters( p.LightFace ) ).ToList()) );
			if ( gmod is not null )
			{
				if ( GmodFaces( chunkName, list, center ) is { } drawn ) AddChild( key.Sky ? sky3d : drawGo, drawn );
				continue;
			}
			var go = GameObject( chunkName, center, Quaternion.Identity );
			var faceComp = MeshComp( mb.ToJson( center, mats.Get ), "None", "On", true );
			AddComponent( go, faceComp );
			// (the 3D skybox's meshes end up in a lightmap of their own, see the end)
			lightmapMeshes?.Add( new LightmapMesh( faceComp, 1, mb.LightTriangles( center ) ) );
			AddChild( key.Sky ? sky3d : drawGo, go );
		}
		roots.Add( (JsonNode)drawGo );

		// ---- displacements
		var dispGo = GameObject( "Displacements", Vector3.Zero, Quaternion.Identity );
		for ( var di = 0; di < world.DispInfos.Length; di++ )
		{
			var polys = BrushGeometry.Displacement( world, di );
			if ( polys.Count == 0 ) continue;
			var dc = polys.Aggregate( Vector3.Zero, ( a, p ) => a + p.Center ) / polys.Count;
			var inSky = InSky( dc + world.Planes[world.Faces[world.DispInfos[di].MapFace].Plane].Normal * 4 );
			if ( inSky && SkyHidden( dc, world.Planes[world.Faces[world.DispInfos[di].MapFace].Plane].Normal ) ) continue;
			if ( !inSky ) foreach ( var dp in polys ) Grow( dp.Points );
			var go = BrushObject( $"displacement_{di}", polys, mats, inSky, lightmapScale: 1, collisionOnly: gmod is not null );
			if ( go is null ) continue;
			var at = ParseVec( go["Position"]!.GetValue<string>().Replace( ',', ' ' ) );
			if ( gmod?.Displacement( di, at ) is >= 0 and var mesh ) AddComponents( go, gmod.World( mesh, at ) );
			if ( !inSky )
			{
				var dispPts = polys.SelectMany( p => p.Points ).ToList();
				drawnParts.Add( ($"displacement_{di}", world.BoxClusters( dispPts.Aggregate( Vector3.Min ), dispPts.Aggregate( Vector3.Max ) )) );
			}
			AddChild( inSky ? sky3d : dispGo, go );
		}
		roots.Add( (JsonNode)dispGo );

		// ---- entities
		var entGo = GameObject( "Entities", Vector3.Zero, Quaternion.Identity );
		var parented = new List<(JsonObject Go, string Parent, Vector3 Origin)>();
		var named = new Dictionary<string, (JsonObject Go, Vector3 Origin)>( StringComparer.OrdinalIgnoreCase );
		var behaviours = 0; var fogDone = false; var soundscapes = 0; var sprites = 0; var beams = 0;
		// moving props: GMod lights each by the leaf ambient at its illumination origin
		// props lit by the engine at run time. Vmdl: what s&box draws; Moves: it doesn't stay where it stands
		var dynProps = new List<(Vector3 Origin, Quaternion Rot, string Model, float Scale, Vector3? LightAt, string? Vmdl, bool Moves)>();
		// Source lights a model at its "lightingorigin" entity when it names one (e.g. an info_lighting), not where it stands
		var originOfName = new Dictionary<string, Vector3>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e0 in ents )
			if ( e0.TryGetValue( "targetname", out var lon ) && lon.Count > 0 && lon[0].Length > 0 && e0.TryGetValue( "origin", out var loo ) && loo.Count > 0 )
				originOfName.TryAdd( lon[0], ParseVec( loo[0] ) );
		// func_areaportalwindow: its target brush stands in for what's behind the window, and is only drawn from far away
		var fading = new List<(JsonObject Go, Vector3 Mins, Vector3 Maxs, string Name)>();
		var glassy = new List<(JsonObject Go, Vector3 Mins, Vector3 Maxs, List<Poly> Faces)>();
		var fadeWindows = new Dictionary<string, (float Start, float End, float Limit)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e0 in ents )
			if ( e0.TryGetValue( "classname", out var fc ) && fc.Count > 0 && fc[0] == "func_areaportalwindow" && e0.TryGetValue( "target", out var ft ) && ft.Count > 0 )
				fadeWindows[ft[0]] = (e0.TryGetValue( "FadeStartDist", out var fs0 ) && float.TryParse( fs0[0], Inv, out var fsv ) ? fsv : 128,
					e0.TryGetValue( "FadeDist", out var fd0 ) && float.TryParse( fd0[0], Inv, out var fdv ) ? fdv : 512,
					e0.TryGetValue( "TranslucencyLimit", out var tl0 ) && float.TryParse( tl0[0], Inv, out var tlv ) ? tlv : 0);
		// the fog a player starts with: the master env_fog_controller (spawnflags 1), else the first one. Others are
		// switched to by map logic (SetFogController), e.g. a dark fog for one room.
		var fogControllers = ents.Where( e => e.TryGetValue( "classname", out var c ) && c.Count > 0 && c[0] == "env_fog_controller" ).ToList();
		var defaultFog = fogControllers.FirstOrDefault( e => e.TryGetValue( "spawnflags", out var f ) && int.TryParse( f[0], out var fl ) && (fl & 1) != 0 ) ?? fogControllers.FirstOrDefault();
		// entities parented (parentname) to something that moves ride along with it, so they can't be static or lightmapped
		var movingNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var parentOf = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e0 in ents )
		{
			string? K0( string key ) => e0.TryGetValue( key, out var v ) && v.Count > 0 ? v[0] : null;
			if ( K0( "targetname" ) is not { Length: > 0 } t0 ) continue;
			if ( (K0( "classname" ) ?? "").ToLowerInvariant() is "func_door" or "func_movelinear" or "func_door_rotating" or "func_tanktrain" or "func_tracktrain" or "func_rotating" ) movingNames.Add( t0 );
			if ( K0( "parentname" ) is { Length: > 0 } p0 ) parentOf[t0] = p0;
		}
		bool Rides( string? parent )
		{
			for ( var n = 0; parent is { Length: > 0 } && n < 16; n++ )
			{
				if ( movingNames.Contains( parent ) ) return true;
				parent = parentOf.TryGetValue( parent, out var up ) ? up : null;
			}
			return false;
		}
		var colorCorrections = 0;
		var decalsGo = GameObject( "Decals", Vector3.Zero, Quaternion.Identity );
		var decalCount = 0;
		var skipped = new SortedDictionary<string, int>();
		var handled = 0; // entities whose work is done elsewhere, or that s&box has no use for
		var ropesGo = GameObject( "Ropes", Vector3.Zero, Quaternion.Identity );
		var effectsGo = GameObject( "Effects", Vector3.Zero, Quaternion.Identity );
		var coverGo = GameObject( "NPC Cover", Vector3.Zero, Quaternion.Identity );
		var ropes = new List<(Vector3 Start, Vector3 End, float Slack, int Type, float Width, string Material, float TextureScale, bool Dangling, bool NoWind)>();
		var ladderWays = new List<(Vector3 Foot, Vector3 Top)>();
		ParticleSystems? particles = null; var particleCount = 0; var effectNotes = new SortedSet<string>( StringComparer.Ordinal );
		(string Name, string Top, string Bottom)? paintedSky = null;
		var spawnClasses = new HashSet<string> { "info_player_start", "info_player_deathmatch", "info_player_combine", "info_player_rebel", "info_player_counterterrorist", "info_player_terrorist", "info_player_teamspawn" };
		string? skyName = null;
		// props that outputs animate (SetAnimation...), and the sequence names they ask for
		var animTargets = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var animNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e0 in ents )
			foreach ( var (k0, vals) in e0 )
			{
				if ( k0.Equals( "DefaultAnim", StringComparison.OrdinalIgnoreCase ) ) { foreach ( var dv in vals ) if ( dv.Length > 0 ) animNames.Add( dv ); continue; }
				if ( !k0.StartsWith( "On", StringComparison.OrdinalIgnoreCase ) ) continue;
				foreach ( var val in vals )
				{
					var parts = val.Split( val.Contains( '\u001b' ) ? '\u001b' : ',' );
					if ( parts.Length < 3 ) continue;
					var inp = parts[1].Trim();
					if ( !inp.Equals( "SetAnimation", StringComparison.OrdinalIgnoreCase ) && !inp.Equals( "SetDefaultAnimation", StringComparison.OrdinalIgnoreCase ) && !inp.Equals( "SetAnimationNoReset", StringComparison.OrdinalIgnoreCase ) ) continue;
					animTargets.Add( parts[0].Trim() );
					if ( parts[2].Trim().Length > 0 ) animNames.Add( parts[2].Trim() );
				}
			}
		foreach ( var e in ents )
		{
			string? K( string key ) => e.TryGetValue( key, out var v ) && v.Count > 0 ? v[0] : null;
			var cls = (K( "classname" ) ?? "").ToLowerInvariant();
			var origin = ParseVec( K( "origin" ) );
			var ang = ParseVec( K( "angles" ) );
			var name = K( "targetname" ) is { Length: > 0 } tn ? $"{cls} ({tn})" : cls;

			if ( cls == "worldspawn" ) { skyName = K( "skyname" ); continue; }
			if ( spawnClasses.Contains( cls ) )
			{
				var go = GameObject( name, origin, FromAngles( 0, ang.Y, 0 ) );
				AddComponent( go, Component( "Sandbox.SpawnPoint" ) );
				AddChild( entGo, go );
				continue;
			}
			if ( cls is "light" or "light_spot" or "light_environment" or "light_dynamic" ) continue; // from the compiled light list below
			if ( cls == "infodecal" && K( "texture" ) is { Length: > 0 } decalTex )
			{
				var dgo = Decal( world, scan, mats, decalTex, origin, true );
				// too far from any surface: the engine doesn't put it on one either
				if ( dgo is null ) { handled++; w( $"  a decal ({decalTex}) at {V3( origin )} touches no surface, so Source doesn't show it either" ); continue; }
				AddChild( InSky( origin ) ? sky3d : decalsGo, dgo );
				decalCount++;
				continue;
			}
			if ( cls is "logic_relay" or "logic_auto" )
			{
				float LN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				var go = GameObject( name, origin, Quaternion.Identity );
				AddComponent( go, Component( "MpPrtLogic",
					("TargetName", K( "targetname" ) ?? ""),
					("AutoFire", cls == "logic_auto"),
					("OnTrigger", Outputs( e, cls == "logic_auto" ? "OnMapSpawn" : "OnTrigger" )),
					("Disabled", LN( "StartDisabled", 0 ) != 0),
					("OnlyOnce", cls == "logic_auto" || ((int)LN( "spawnflags", 0 ) & 1) != 0) ) );
				AddChild( entGo, go );
				behaviours++;
				continue;
			}
			{
				float PN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				var pflags = (int)PN( "spawnflags", 0 );
				JsonObject? comp = null;
				switch ( cls )
				{
					case "env_shake":
						comp = Component( "MpPrtShake", ("TargetName", K( "targetname" ) ?? ""), ("Amplitude", PN( "amplitude", 4 )), ("Frequency", PN( "frequency", 40 )),
							("Duration", PN( "duration", 1 )), ("Radius", PN( "radius", 500 )), ("Everyone", (pflags & 1) != 0), ("InAir", (pflags & 4) != 0) );
						break;
					case "point_message":
						if ( PN( "developeronly", 0 ) != 0 ) { handled++; continue; }
						comp = Component( "MpPrtMessage", ("TargetName", K( "targetname" ) ?? ""), ("Message", K( "message" ) ?? ""), ("Radius", PN( "radius", 128 )), ("StartOn", (pflags & 1) == 0) );
						break;
					// named points other entities move things to
					case "info_teleport_destination" or "info_target" or "info_landmark" or "path_corner":
						if ( K( "targetname" ) is not { Length: > 0 } ) break;
						comp = Component( "MpPrtEntity", ("TargetName", K( "targetname" ) ?? "") );
						break;
					case "path_track":
						comp = Component( "MpPrtPathTrack", ("TargetName", K( "targetname" ) ?? ""), ("Next", K( "target" ) ?? ""), ("AltPath", K( "altpath" ) ?? ""),
							("Speed", PN( "speed", 0 )), ("Disabled", (pflags & 1) != 0), ("FireOnce", (pflags & 2) != 0), ("Teleport", (pflags & 16) != 0), ("OrientationType", (int)PN( "orientationtype", 1 )),
							("OnPass", Outputs( e, "OnPass" )), ("OnTeleport", Outputs( e, "OnTeleport" )) );
						break;
					case "logic_measure_movement":
						comp = Component( "MpPrtMeasureMovement", ("TargetName", K( "targetname" ) ?? ""),
							("MeasureTarget", K( "MeasureTarget" ) ?? ""), ("MeasureReference", K( "MeasureReference" ) ?? ""),
							("Target", K( "Target" ) ?? ""), ("TargetReference", K( "TargetReference" ) ?? ""),
							("TargetScale", PN( "TargetScale", 1 )), ("MeasureType", (int)PN( "MeasureType", 0 )) );
						break;
					case "point_teleport":
						comp = Component( "MpPrtPointTeleport", ("TargetName", K( "targetname" ) ?? ""), ("Target", K( "target" ) ?? "") );
						break;
					case "logic_timer":
						comp = Component( "MpPrtTimer", ("TargetName", K( "targetname" ) ?? ""),
							("RefireTime", PN( "RefireTime", 1 )), ("UseRandomTime", PN( "UseRandomTime", 0 ) != 0),
							("LowerRandomBound", PN( "LowerRandomBound", 1 )), ("UpperRandomBound", PN( "UpperRandomBound", 5 )),
							("Disabled", PN( "StartDisabled", 0 ) != 0), ("OnTimer", Outputs( e, "OnTimer" )) );
						break;
					case "math_counter":
						comp = Component( "MpPrtCounter", ("TargetName", K( "targetname" ) ?? ""),
							("Value", PN( "startvalue", 0 )), ("Min", PN( "min", 0 )), ("Max", PN( "max", 0 )),
							("Disabled", PN( "StartDisabled", 0 ) != 0),
							("OnHitMax", Outputs( e, "OnHitMax" )), ("OnHitMin", Outputs( e, "OnHitMin" )) );
						break;
					case "point_template":
					{
						var tl = new List<string>();
						for ( var ti = 1; ti <= 16; ti++ ) if ( K( $"Template{ti:00}" ) is { Length: > 0 } tpl ) tl.Add( tpl );
						comp = Component( "MpPrtTemplate", ("TargetName", K( "targetname" ) ?? ""), ("Templates", string.Join( ",", tl )),
							("KeepTemplates", (pflags & 1) != 0), ("OnEntitySpawned", Outputs( e, "OnEntitySpawned" )) );
						break;
					}
					case "ambient_generic":
						comp = Component( "MpPrtSound", ("TargetName", K( "targetname" ) ?? ""), ("Sound", sounds.Get( K( "message" ) ) ?? ""),
							("Radius", PN( "radius", 1250 )), ("Volume", Math.Clamp( PN( "health", 10 ) / 10f, 0, 1 )),
							("Everywhere", (pflags & 1) != 0), ("StartSilent", (pflags & 16) != 0), ("Once", (pflags & 32) != 0) );
						break;
					case "color_correction":
						if ( !opt.ColorCorrection ) w( $"  color_correction {K( "filename" )} left out (--no-color-correction)" );
						else if ( ColorTable( scan, bsp.Name, K( "filename" ), assets ) is { } ccTable )
							comp = Component( "MpPrtColorCorrection", ("TargetName", K( "targetname" ) ?? ""), ("TablePath", ccTable),
								("MinFalloff", PN( "minfalloff", -1 )), ("MaxFalloff", PN( "maxfalloff", -1 )), ("MaxWeight", Math.Clamp( PN( "maxweight", 1 ), 0, 1 )),
								("FadeIn", PN( "fadeinduration", 0 )), ("FadeOut", PN( "fadeoutduration", 0 )), ("StartDisabled", PN( "StartDisabled", 0 ) != 0) );
						else w( $"  color_correction: no lookup table at {K( "filename" )}" );
						if ( comp is not null ) colorCorrections++;
						break;
					case "env_fade":
					{
						var fc = ParseVec( K( "rendercolor" ) ?? "0 0 0" ) / 255f;
						comp = Component( "MpPrtFade", ("TargetName", K( "targetname" ) ?? ""),
							("FadeColor", $"{F( fc.X )},{F( fc.Y )},{F( fc.Z )},{F( Math.Clamp( PN( "renderamt", 255 ) / 255f, 0, 1 ) )}"),
							("Duration", PN( "duration", 2 )), ("HoldTime", PN( "holdtime", 0 )),
							("FadeFrom", (pflags & 1) != 0), ("StayOut", (pflags & 8) != 0) );
						break;
					}
					case "logic_case":
					{
						var cases = new List<string>(); var outs = new List<string>();
						for ( var ci = 1; ci <= 16; ci++ )
						{
							cases.Add( K( $"Case{ci:00}" ) ?? "" );
							outs.Add( Outputs( e, $"OnCase{ci:00}" ) );
						}
						comp = Component( "MpPrtCase", ("TargetName", K( "targetname" ) ?? ""),
							("Cases", string.Join( "\u001f", cases )), ("CaseOutputs", string.Join( "\u001e", outs )),
							("OnDefault", Outputs( e, "OnDefault" )) );
						break;
					}
				}
				if ( comp is not null )
				{
					var go = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ) );
					AddComponent( go, comp );
					AddChild( entGo, go );
					behaviours++;
					continue;
				}
			}
			if ( cls is "keyframe_rope" or "move_rope" )
			{
				// a rope hangs from each of these to the one its NextKey names
				float RN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				if ( K( "NextKey" ) is { Length: > 0 } next && originOfName.TryGetValue( next, out var ropeEnd ) && ropeEnd != origin )
					ropes.Add( (origin, ropeEnd, RN( "Slack", 0 ), (int)RN( "Type", 0 ), RN( "Width", 2 ), K( "RopeMaterial" ) is { Length: > 0 } rm ? rm : "cable/cable", RN( "TextureScale", 1 ), RN( "Dangling", 0 ) != 0, RN( "NoWind", 0 ) != 0) );
				continue;
			}
			if ( cls == "info_particle_system" && K( "effect_name" ) is { Length: > 0 } fxName )
			{
				particles ??= new ParticleSystems( scan, bsp.Name, mats.Problems );
				if ( particles.Find( fxName ) is not { } system ) { effectNotes.Add( $"particle system '{fxName}' is not in any particle file" ); skipped[cls] = skipped.GetValueOrDefault( cls ) + 1; continue; }
				var parts = new[] { system }.Concat( system.List( "children" ).SelectMany( c => c.Attr.GetValueOrDefault( "child" ) is ParticleSystems.Element ce ? [ce] : Array.Empty<ParticleSystems.Element>() ) );
				var startActive = K( "start_active" ) is { } sa && sa != "0";
				var pgo = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ) );
				var made = 0; var drawDist = 0f;
				foreach ( var part in parts )
				{
					if ( ParticleSystems.Convert( part, mats, SpriteJson, Component ) is not { } fx ) { effectNotes.Add( $"particle system '{part.Name}' can't be drawn as sprites" ); continue; }
					// boxes and offsets are along the map's axes, whichever way the entity points
					var child = GameObject( part.Name, Vector3.Transform( fx.Offset, Quaternion.Inverse( FromAngles( ang.X, ang.Y, ang.Z ) ) ), Quaternion.Inverse( FromAngles( ang.X, ang.Y, ang.Z ) ) );
					fx.Emitter["__enabled"] = false;
					AddComponent( child, fx.ParticleEffect ); AddComponent( child, fx.Emitter ); AddComponent( child, fx.Sprite );
					AddChild( pgo, child );
					if ( made++ == 0 ) drawDist = fx.DrawDistance;
					foreach ( var left in fx.LeftOut ) if ( left != "child systems" ) effectNotes.Add( $"particle system '{part.Name}': '{left}' left out" );
				}
				if ( made == 0 ) { skipped[cls] = skipped.GetValueOrDefault( cls ) + 1; continue; }
				AddComponent( pgo, Component( "MpPrtParticles", ("TargetName", K( "targetname" ) ?? ""), ("StartOn", startActive), ("DrawDistance", drawDist) ) );
				AddChild( effectsGo, pgo );
				particleCount++;
				continue;
			}
			if ( cls == "env_wind" )
			{
				// what sways in it: the ropes. The falling snow keeps its own course, as in Source
				float WN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				var wgo = GameObject( name, origin, Quaternion.Identity );
				AddComponent( wgo, Component( "MpPrtWind", ("MinWind", WN( "minwind", 20 )), ("MaxWind", WN( "maxwind", 50 )), ("MinGust", WN( "mingust", 100 )), ("MaxGust", WN( "maxgust", 250 )),
					("MinGustDelay", WN( "mingustdelay", 10 )), ("MaxGustDelay", WN( "maxgustdelay", 20 )), ("GustDuration", WN( "gustduration", 5 )), ("GustDirChange", WN( "gustdirchange", 20 )), ("Yaw", ang.Y) ) );
				AddChild( effectsGo, wgo );
				continue;
			}
			if ( cls == "env_sun" )
			{
				float UN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				Vector3 toSun;
				if ( UN( "use_angles", 0 ) != 0 )
				{
					var up = UN( "pitch", 0 ); if ( up == 0 ) up = ang.X;
					var (py, pp) = (ang.Y * MathF.PI / 180, up * MathF.PI / 180);
					toSun = -new Vector3( MathF.Cos( pp ) * MathF.Cos( py ), MathF.Cos( pp ) * MathF.Sin( py ), MathF.Sin( pp ) );
				}
				else if ( K( "target" ) is { Length: > 0 } sunAt && originOfName.TryGetValue( sunAt, out var sunTo ) && sunTo != origin ) toSun = Vector3.Normalize( origin - sunTo );
				else { handled++; continue; }
				// two sprites: the sun, and an overlay with its own colour and size when it has them
				var sunCol = ParseVec( K( "rendercolor" ) ?? "100 80 80" ); var sunSize = UN( "size", 16 );
				var overCol = ParseVec( K( "overlaycolor" ) ?? "0 0 0" ); var overSize = UN( "overlaysize", -1 );
				var sunMade = 0;
				foreach ( var (mat, col, size) in new[] { (K( "material" ), sunCol, sunSize), (K( "overlaymaterial" ), overCol == Vector3.Zero ? sunCol : overCol, overSize < 0 ? sunSize : overSize) } )
				{
					if ( size <= 0 || mats.SpriteTexture( mat is { Length: > 0 } ? mat : "sprites/light_glow02_add_noz", true ) is not { } stex ) continue;
					// the engine scales the colour so that its strongest channel is full
					var top = MathF.Max( MathF.Max( col.X, col.Y ), MathF.Max( col.Z, 1 ) );
					var sgo = GameObject( name, origin, Quaternion.Identity );
					AddComponent( sgo, Component( "Sandbox.SpriteRenderer", ("Sprite", SpriteJson( stex.Png )), ("Size", "1,1"), ("Color", "0,0,0,1"), ("Additive", true), ("Billboard", "Always"),
						("Lighting", false), ("Shadows", false), ("Opaque", false), ("FogStrength", 0) ) );
					AddComponent( sgo, Component( "MpPrtSun", ("TargetName", K( "targetname" ) ?? ""), ("Direction", $"{F( toSun.X )},{F( toSun.Y )},{F( toSun.Z )}"), ("Size", size),
						("GlowColor", $"{F( col.X / top )},{F( col.Y / top )},{F( col.Z / top )},1"), ("StartOn", true) ) );
					AddChild( effectsGo, sgo );
					sunMade++;
				}
				if ( sunMade == 0 ) skipped[cls] = skipped.GetValueOrDefault( cls ) + 1;
				continue;
			}
			if ( cls == "env_skypaint" )
			{
				paintedSky = ($"{bsp.Name}_painted", K( "topcolor" ) ?? "0.2 0.5 1.0", K( "bottomcolor" ) ?? "0.8 1.0 1.0");
				continue;
			}
			if ( cls is "env_soundscape" or "env_soundscape_proxy" or "env_soundscape_triggerable" )
			{
				// this kind only sounds where a trigger_soundscape names it
				if ( cls == "env_soundscape_triggerable" ) { handled++; continue; }
				// the ambient sound of an area: s&box's soundscape trigger, the newest one entered keeps playing like Source's
				var scapeName = K( "soundscape" );
				if ( cls == "env_soundscape_proxy" && K( "MainSoundscapeName" ) is { Length: > 0 } main )
					scapeName = ents.FirstOrDefault( x => x.TryGetValue( "targetname", out var t ) && t.Count > 0 && t[0].Equals( main, StringComparison.OrdinalIgnoreCase )
						&& x.TryGetValue( "soundscape", out var ss ) && ss.Count > 0 ) is { } me ? me["soundscape"][0] : null;
				var scape = sounds.Soundscape( scapeName );
				if ( scape.Length > 0 )
				{
					var radius = float.TryParse( K( "radius" ), Inv, out var sr ) ? sr : 128;
					var sgo = GameObject( name, origin, Quaternion.Identity );
					AddComponent( sgo, Component( "Sandbox.SoundscapeTrigger", ("Type", radius < 0 ? "Point" : "Sphere"), ("Radius", radius < 0 ? 100000 : radius),
						("Soundscape", new JsonObject { ["Path"] = scape }), ("StayActiveOnExit", true), ("Volume", 1) ) );
					AddChild( entGo, sgo );
					soundscapes++;
				}
				continue;
			}
			if ( cls is "env_sprite" or "env_glow" or "point_spotlight" or "env_laser" )
			{
				// Source's glows, drawn as Source draws them (sbox/MpPrtGlow.csx); a sprite that isn't added to the picture is a plain sprite
				float SN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				var sflags = (int)SN( "spawnflags", 0 );
				var rmode = (int)SN( "rendermode", cls == "point_spotlight" ? 0 : 9 );
				var col = ParseVec( K( "rendercolor" ) ?? "255 255 255" ) / 255f;
				var amt = Math.Clamp( SN( "renderamt", 255 ) / 255f, 0, 1 );
				var hdr = SN( "HDRColorScale", 1 );
				var tname = K( "targetname" ) ?? "";
				// a sprite with no name is always on; a named one only with "Start on" (spawnflag 1). Spotlights and lasers: flag 1.
				var startOn = cls is "env_sprite" or "env_glow" ? tname.Length == 0 || (sflags & 1) != 0 : (sflags & 1) != 0;
				var rgo = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ) );
				var made = false;
				void Glow( int kind, string image, Vector3 tint, float size, float proxy, Vector3 to = default, string? halo = null, float scroll = 0 )
				{
					to = Vector3.Transform( to, Quaternion.Inverse( FromAngles( ang.X, ang.Y, ang.Z ) ) );
					AddComponent( rgo, Component( "MpPrtGlow", ("Kind", kind), ("Image", TextureJson( image )), ("Halo", halo is null ? null : TextureJson( halo )),
						("Tint", $"{F( tint.X )},{F( tint.Y )},{F( tint.Z )}"), ("Size", size), ("Proxy", proxy), ("Scroll", scroll), ("End", $"{F( to.X )},{F( to.Y )},{F( to.Z )}") ) );
					made = true;
				}
				if ( cls is "env_sprite" or "env_glow" )
				{
					var scale = SN( "scale", 1 );
					if ( scale <= 0 ) scale = 1;
					if ( rmode is 3 or 5 or 9 )
					{
						if ( mats.GlowTexture( K( "model" ) ) is { } glow )
						{
							Glow( rmode switch { 9 => 0, 3 => 1, _ => 2 }, glow.Png, col * amt * hdr, glow.W * scale / 2, SN( "GlowProxySize", 2 ) );
							sprites++;
						}
					}
					else if ( mats.SpriteTexture( K( "model" ), false ) is { } tex )
					{
						var size = tex.W * scale;
						var c = col * hdr;
						AddComponent( rgo, Component( "Sandbox.SpriteRenderer", ("Sprite", SpriteJson( tex.Png )), ("Size", $"{F( size )},{F( size )}"),
							("Color", $"{F( c.X )},{F( c.Y )},{F( c.Z )},{F( amt )}"), ("Additive", false), ("Billboard", "Always"),
							("Lighting", false), ("Shadows", false), ("Opaque", false), ("FogStrength", 1) ) );
						made = true; sprites++;
					}
				}
				else if ( cls == "point_spotlight" )
				{
					// a cone until it hits something or reaches its length (CPointSpotlight::SpotlightCreate; only one that hangs on
					// a moving entity goes on updating, and further), and a halo at the lamp
					var length = SN( "spotlightlength", 500 ); if ( length <= 0 ) length = 500;
					var width = SN( "spotlightwidth", 50 ); if ( width <= 0 ) width = 10;
					var way = AngleForward( ang ) * length;
					if ( mats.GlowTexture( "sprites/glow_test02.vmt" ) is { } cone )
					{
						Glow( 4, cone.Png, col * hdr, MathF.Min( width, 102.3f ), 8, way * world.TraceSolid( origin, origin + way ), mats.GlowTexture( "sprites/light_glow03.vmt" )?.Png );
						beams++;
					}
				}
				else
				{
					// env_laser's beam runs to its LaserTarget entity
					var tgt = K( "LaserTarget" );
					var te = ents.FirstOrDefault( x => x.TryGetValue( "targetname", out var t ) && t.Count > 0 && t[0].Equals( tgt, StringComparison.OrdinalIgnoreCase ) );
					var end = te is not null && te.TryGetValue( "origin", out var to ) ? ParseVec( to[0] ) : origin + AngleForward( ang ) * 512;
					// an entity's "renderamt" only counts with a render mode (C_BaseEntity::ComputeFxBlend): without one the beam is at
					// full brightness
					var bright = SN( "rendermode", 0 ) == 0 ? 1 : amt;
					if ( mats.GlowTexture( K( "texture" ) ?? "sprites/laserbeam.vmt" ) is { } laser )
					{
						Glow( 3, laser.Png, col * bright * hdr, SN( "width", 2 ), 2, end - origin, scroll: SN( "TextureScroll", 0 ) );
						beams++;
					}
				}
				if ( made )
				{
					if ( tname.Length > 0 || !startOn )
						AddComponent( rgo, Component( "MpPrtRenderToggle", ("TargetName", tname), ("StartOn", startOn) ) );
					AddChild( entGo, rgo );
					if ( K( "parentname" ) is { Length: > 0 } spp ) parented.Add( (rgo, spp, origin) );
				}
				continue;
			}
			if ( cls == "env_steam" && (K( "type" ) ?? "0") == "0" && mats.SpriteTexture( "particle/particle_smokegrenade", false ) is { } puff )
			{
				// a jet of steam (C_SteamJet): puffs that leave along the entity's forward axis, spread sideways, turn, grow from
				// StartSize to EndSize and fade in and out again (a sine) by the time they have gone JetLength
				float SN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				JsonNode Between( float a, float b ) => new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Seed", ["Constants"] = $"{F( a )},{F( b )},0,0" };
				var speed = SN( "Speed", 120 ); var spread = SN( "SpreadSpeed", 15 ); var roll = SN( "rollspeed", 8 ); var rate = SN( "Rate", 26 );
				float from = SN( "StartSize", 10 ), to = SN( "EndSize", 25 ), life = SN( "JetLength", 80 ) / MathF.Max( speed, 1 ), biggest = MathF.Max( from, MathF.Max( to, 0.01f ) );
				var tint = ParseVec( K( "rendercolor" ) ?? "255 255 255" ) / 255f;
				var solid = Math.Clamp( SN( "renderamt", 255 ) / 255f, 0.001f, 1 );
				if ( life <= 0 || rate <= 0 ) continue;
				var steam = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ) );
				AddComponent( steam, Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", (int)Math.Clamp( rate * life * 1.5f, 10, 1000 )), ("Lifetime", life), ("LocalSpace", 1),
					("InitialVelocity", new JsonObject { ["X"] = Between( speed, speed ), ["Y"] = Between( -spread, spread ), ["Z"] = Between( -spread, spread ) }), ("StartVelocity", 0),
					("ApplyColor", true), ("ApplyAlpha", true), ("Alpha", OverLife( t => solid * MathF.Sin( t * MathF.PI ), solid )), ("Tint", $"{F( tint.X )},{F( tint.Y )},{F( tint.Z )},1"),
					("ApplyShape", true), ("InitialScale", 1), ("Scale", OverLife( t => from + (to - from) * t, biggest )),
					("ApplyRotation", true), ("InitialRoll", Between( 0, 360 )), ("AngularVelocity", new JsonObject { ["X"] = 0, ["Y"] = 0, ["Z"] = Between( -roll, roll ) }), ("Collision", false) ) );
				AddComponent( steam, Component( "Sandbox.ParticleBoxEmitter", ("Loop", true), ("Duration", 10), ("Burst", 0), ("Rate", rate), ("Size", "0,0,0") ) );
				// spawnflag 1: emissive, not lit by the room
				AddComponent( steam, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( puff.Png )), ("Scale", 1), ("Additive", false), ("Lighting", ((int)SN( "spawnflags", 0 ) & 1) == 0),
					("Shadows", false), ("Opaque", false), ("FogStrength", 1) ) );
				if ( (K( "targetname" ) ?? "") != "" || K( "InitialState" ) == "0" )
					AddComponent( steam, Component( "MpPrtRenderToggle", ("TargetName", K( "targetname" ) ?? ""), ("StartOn", K( "InitialState" ) != "0") ) );
				AddChild( entGo, steam );
				if ( K( "parentname" ) is { Length: > 0 } steamParent ) parented.Add( (steam, steamParent, origin) );
				particleCount++;
				continue;
			}
			if ( cls == "env_spark" && mats.SpriteTexture( "effects/spark", true ) is { } spark )
			{
				float SN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
				var sparkFlags = (int)SN( "spawnflags", 0 );
				var sgo = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ) );
				var maker = Component( "MpPrtSpark", ("TargetName", K( "targetname" ) ?? ""), ("StartOn", (sparkFlags & 64) != 0), ("MaxDelay", SN( "MaxDelay", 0 )), ("Magnitude", (int)SN( "Magnitude", 1 )),
					("TrailLength", (int)SN( "TrailLength", 1 )), ("Directional", (sparkFlags & 512) != 0), ("SparkSound", (sparkFlags & 256) != 0 ? "" : sounds.Get( "DoSpark" )), ("OnSpark", Outputs( e, "OnSpark" )),
					("TrailAspect", (float)spark.W / spark.H) );
				// what FX_ElectricSpark draws, each with its own picture; MpPrtSpark moves the particles and sets how they look
				void Drawn( string slot, string png, int most, bool additive, bool stretch )
				{
					var dgo = GameObject( slot.ToLowerInvariant(), Vector3.Zero, Quaternion.Identity );
					var effect = Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", most), ("Lifetime", 1), ("StartVelocity", 0), ("ApplyColor", false), ("ApplyAlpha", false), ("ApplyShape", false),
						("ApplyRotation", false), ("Force", false), ("Collision", false) );
					AddComponent( dgo, effect );
					// a second of travel is the ribbon's whole length, so a particle's velocity says how long it is
					AddComponent( dgo, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( png )), ("Scale", 1), ("Additive", additive), ("Lighting", false), ("Shadows", false), ("Opaque", false),
						("FogStrength", 1), ("VelocityStretch", stretch), ("StretchTime", 1) ) );
					AddChild( sgo, dgo );
					maker[slot] = new JsonObject { ["_type"] = "component", ["component_id"] = effect["__guid"]!.GetValue<string>(), ["go"] = dgo["__guid"]!.GetValue<string>(), ["component_type"] = "ParticleEffect" };
				}
				Drawn( "Trails", spark.Png, 600, true, true );
				if ( mats.SpriteTexture( "effects/yellowflare_noz", true ) is { } flare ) Drawn( "Flares", flare.Png, 32, true, false );
				if ( mats.SpriteTexture( "particle/particle_noisesphere", false ) is { } dust ) Drawn( "Smoke", dust.Png, 16, false, false );
				if ( (sparkFlags & 128) != 0 && mats.SpriteTexture( "sprites/glow01", true ) is { } halo )
				{
					Drawn( "Glow", halo.Png, 16, true, false );
					maker["GlowSize"] = halo.W * 1.5f;
				}
				AddComponent( sgo, maker );
				if ( K( "parentname" ) is { Length: > 0 } sparkParent ) parented.Add( (sgo, sparkParent, origin) );
				AddChild( entGo, sgo );
				particleCount++;
				continue;
			}
			// where combat NPCs take cover: s&box has no such points of its own, so they are left for a gamemode's NPCs to find by tag
			if ( cls is "info_node_hint" or "info_hint" && K( "hinttype" ) is "100" or "101" && K( "StartHintDisabled" ) != "1" )
			{
				AddChild( coverGo, GameObject( K( "hinttype" ) == "100" ? "cover (standing)" : "cover (crouched)", origin, FromAngles( 0, ang.Y, 0 ), K( "hinttype" ) == "100" ? "npc_cover" : "npc_cover,npc_cover_low" ) );
				handled++;
				continue;
			}
			if ( cls == "func_useableladder" )
			{
				// a ladder is a line the player's origin climbs along; s&box climbs trigger boxes tagged "ladder", facing
				// across their thin side. The wall it leans on is the nearest solid side.
				var p0 = ParseVec( K( "point0" ) ); var p1 = ParseVec( K( "point1" ) );
				var mid = (p0 + p1) / 2;
				var height = MathF.Abs( p0.Z - p1.Z ) + 72;
				var wallDir = Vector3.UnitX; var best = 2f;
				foreach ( var d in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY } )
				{
					var fr = world.TraceSolid( mid, mid + d * 96 );
					if ( fr < best ) { best = fr; wallDir = d; }
				}
				var lgo = GameObject( "func_useableladder", new Vector3( mid.X, mid.Y, MathF.Min( p0.Z, p1.Z ) - 36 + height / 2 ),
					FromDirection( wallDir ), "ladder" );
				AddComponent( lgo, Component( "Sandbox.BoxCollider", ("Scale", V3( new Vector3( 24, 40, height ) )), ("Center", "0,0,0"), ("IsTrigger", true), ("Static", true) ) );
				// getting off: like Source, a player at either end is moved to the nearest info_ladder_dismount there
				var top = p0.Z > p1.Z ? p0 : p1; var bottom = p0.Z > p1.Z ? p1 : p0;
				var dismounts = ents.Where( x => x.TryGetValue( "classname", out var dc ) && dc.Count > 0 && dc[0] == "info_ladder_dismount" && x.TryGetValue( "origin", out _ ) )
					.Select( x => ParseVec( x["origin"][0] ) )
					.Where( d => Vector3.Distance( d, top ) < 160 || Vector3.Distance( d, bottom ) < 160 )
					.Select( d => $"{F( d.X )},{F( d.Y )},{F( d.Z )}" ).ToList();
				AddComponent( lgo, Component( "MpPrtLadder", ("Top", $"{F( top.X )},{F( top.Y )},{F( top.Z )}"), ("Bottom", $"{F( bottom.X )},{F( bottom.Y )},{F( bottom.Z )}"),
					("Dismounts", string.Join( ";", dismounts )) ) );
				AddChild( entGo, lgo );
				// the way up for NPCs: from the ladder's foot, level with where they get on, to where they get off at the top
				Vector3? Landing( Vector3 end ) => ents.Where( x => x.TryGetValue( "classname", out var dc ) && dc.Count > 0 && dc[0] == "info_ladder_dismount" && x.TryGetValue( "origin", out _ ) )
					.Select( x => (Vector3?)ParseVec( x["origin"][0] ) ).Where( d => Vector3.Distance( d!.Value, end ) < 160 && Vector3.Distance( d.Value, end ) < Vector3.Distance( d.Value, end == top ? bottom : top ) ).OrderBy( d => Vector3.Distance( d!.Value, end ) ).FirstOrDefault();
				ladderWays.Add( (new Vector3( bottom.X, bottom.Y, Landing( bottom )?.Z ?? bottom.Z ), Landing( top ) ?? top) );
				behaviours++;
				continue;
			}
			if ( cls == "env_cubemap" )
			{
				var go = GameObject( name, origin, Quaternion.Identity );
				AddComponent( go, Component( "Sandbox.EnvmapProbe", ("Projection", "Sphere"), ("Bounds", new JsonObject { ["Mins"] = "-512,-512,-512", ["Maxs"] = "512,512,512" }) ) );
				AddChild( entGo, go );
				continue;
			}
			if ( cls == "env_fog_controller" )
			{
				var col = ParseVec( K( "fogcolor" ) ) / 255f;
				var go = GameObject( name, origin, Quaternion.Identity );
				var fStart = float.TryParse( K( "fogstart" ), Inv, out var fs ) ? fs : 0;
				var fEnd = float.TryParse( K( "fogend" ), Inv, out var fe ) ? fe : 10000;
				// Source fog: even distance fog that never gets thicker than fogmaxdensity
				var fMax = float.TryParse( K( "fogmaxdensity" ), Inv, out var fm ) && fm > 0 ? Math.Clamp( fm, 0, 1 ) : 1;
				// every controller becomes a fog; the one players start with is on, the rest wait for SetFogController
				var fogOn = K( "fogenable" ) == "1";
				var startsOn = e == defaultFog && fogOn && !fogDone;
				if ( startsOn ) fogDone = true;
				AddComponent( go, Component( "MpPrtFog", ("TargetName", K( "targetname" ) ?? ""), ("FogOn", fogOn) ) );
				var fogComp = Component( "Sandbox.Fog",
					("FogEnabled", true), ("DistanceEnabled", true), ("Mode", "Distance"), ("DistanceMetric", "ViewDepth"),
					("DistanceRange", $"{F( fStart )},{F( fEnd )}"), ("StartDistance", fStart), ("FalloffExponent", 1),
					("MaximumOpacity", fMax), ("HeightEnabled", false), ("ColorSource", "Constant"),
					("Color", $"{F( col.X )},{F( col.Y )},{F( col.Z )},1"), ("DirectionalColorEnabled", false), ("SunLightingEnabled", false) );
				fogComp["__enabled"] = startsOn;
				AddComponent( go, fogComp );
				AddChild( entGo, go );
				continue;
			}
			// brush entities: geometry now, behaviour (doors, buttons, triggers) in a later phase
			if ( K( "model" ) is { } model && model.StartsWith( '*' ) && int.TryParse( model[1..], out var mi ) && mi > 0 && mi < world.Models.Length )
			{
				if ( cls == "trigger_soundscape" )
				{
					var by = K( "soundscape" ) ?? "";
					var scapeEnt = ents.FirstOrDefault( x => x.TryGetValue( "targetname", out var t ) && t.Count > 0 && t[0].Equals( by, StringComparison.OrdinalIgnoreCase ) );
					var scape = sounds.Soundscape( scapeEnt is not null && scapeEnt.TryGetValue( "soundscape", out var ss ) && ss.Count > 0 ? ss[0] : null );
					if ( scape.Length > 0 )
					{
						var sm = world.Models[mi]; var smin = sm.Mins; var smax = sm.Maxs;
						if ( IsCentered( world, mi ) ) { smin += origin; smax += origin; }
						var sgo = GameObject( name, (smin + smax) / 2, Quaternion.Identity );
						AddComponent( sgo, Component( "Sandbox.SoundscapeTrigger", ("Type", "Box"), ("BoxSize", V3( (smax - smin) / 2 )),
							("Soundscape", new JsonObject { ["Path"] = scape }), ("StayActiveOnExit", true), ("Volume", 1) ) );
						AddChild( entGo, sgo );
						soundscapes++;
					}
					continue;
				}
				if ( cls == "func_precipitation" && K( "preciptype" ) == "3" && mats.SpriteTexture( "particle/snow", false ) is { } flake )
				{
					// falling snow (CClient_Precipitation's snowfall particles)
					var pm = world.Models[mi]; var pmin = pm.Mins; var pmax = pm.Maxs;
					if ( IsCentered( world, mi ) ) { pmin += origin; pmax += origin; }
					var sgo = GameObject( name, (pmin + pmax) / 2, Quaternion.Identity );
					AddComponent( sgo, Component( "MpPrtSnowfall", ("Mins", V3( pmin )), ("Maxs", V3( pmax )) ) );
					var flakes = GameObject( "snow", Vector3.Zero, Quaternion.Identity );
					JsonNode Between( string a, string b ) => new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Seed", ["Constants"] = $"{a},{b},0,0" };
					AddComponent( flakes, Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", 500), ("Lifetime", 10),
						("InitialVelocity", new JsonObject { ["X"] = Between( "-5", "5" ), ["Y"] = Between( "-5", "5" ), ["Z"] = Between( "-52", "-37" ) }), ("StartVelocity", 0),
						("ApplyColor", true), ("ApplyAlpha", true), ("Alpha", 1), ("Tint", "0.588,0.686,0.784,1"), ("ApplyShape", true), ("InitialScale", 2), ("Scale", 1),
						("Collision", true), ("CollisionRadius", 1), ("DieOnCollisionChance", 1) ) );
					var snowEmit = Component( "Sandbox.ParticleBoxEmitter", ("Loop", true), ("Duration", 10), ("Burst", 0), ("Rate", 0), ("Size", "1,1,1") );
					snowEmit["__enabled"] = false;
					AddComponent( flakes, snowEmit );
					AddComponent( flakes, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( flake.Png )), ("Scale", 1), ("Additive", false), ("Lighting", false),
						("Shadows", false), ("Opaque", false), ("FogStrength", 1) ) );
					AddChild( sgo, flakes );
					AddChild( effectsGo, sgo );
					particleCount++;
					continue;
				}
				if ( cls == "func_precipitation" && (K( "preciptype" ) ?? "0") == "0" && mats.SpriteTexture( "particle/rain", false ) is { } drop )
				{
					// rain (CClient_Precipitation's tracers): renderamt is how much of it
					var pm = world.Models[mi]; var pmin = pm.Mins; var pmax = pm.Maxs;
					if ( IsCentered( world, mi ) ) { pmin += origin; pmax += origin; }
					var density = (float.TryParse( K( "renderamt" ), System.Globalization.NumberStyles.Float, Inv, out var ramt ) ? Math.Clamp( ramt, 0, 255 ) : 255) / 255f * 0.001f;
					var life = (pmax.Z - pmin.Z) / 425;
					if ( density <= 0 || life <= 0 ) continue;
					var levels = waterLevels.Where( l => l.Z > pmin.Z && l.Z < pmax.Z && l.Maxs.X > pmin.X && l.Mins.X < pmax.X && l.Maxs.Y > pmin.Y && l.Mins.Y < pmax.Y )
						.SelectMany( l => new[] { l.Z, l.Mins.X, l.Mins.Y, l.Maxs.X, l.Maxs.Y } ).Select( F );
					var rgo = GameObject( name, (pmin + pmax) / 2, Quaternion.Identity );
					AddComponent( rgo, Component( "MpPrtRain", ("Mins", V3( pmin )), ("Maxs", V3( pmax )), ("Density", density), ("Water", string.Join( ",", levels )) ) );
					var drops = GameObject( "rain", Vector3.Zero, Quaternion.Identity );
					// as many as can be in the air at once around one player
					AddComponent( drops, Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", (int)Math.Clamp( 1500f * 1500 * density * life * 1.2f, 100, 10000 )), ("Lifetime", life),
						("StartVelocity", 0), ("ApplyColor", true), ("ApplyAlpha", false), ("Tint", "1,1,1,1"), ("ApplyShape", false), ("Collision", false) ) );
					AddComponent( drops, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( drop.Png )), ("Scale", 1), ("Additive", false), ("Lighting", false),
						("Shadows", false), ("Opaque", false), ("FogStrength", 1), ("VelocityStretch", true), ("StretchTime", 0.05f) ) ); // a tenth of a second long: s&box draws it twice this long
					AddChild( rgo, drops );
					AddChild( effectsGo, rgo );
					particleCount++;
					continue;
				}
				if ( cls == "env_bubbles" && mats.SpriteTexture( "sprites/bubble", false ) is { } bubble )
				{
					// a column of bubbles (CBubbling)
					float BN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
					var pm = world.Models[mi]; var pmin = pm.Mins; var pmax = pm.Maxs;
					if ( IsCentered( world, mi ) ) { pmin += origin; pmax += origin; }
					var bgo = GameObject( name, (pmin + pmax) / 2, Quaternion.Identity );
					AddComponent( bgo, Component( "MpPrtBubbles", ("TargetName", K( "targetname" ) ?? ""), ("StartOn", ((int)BN( "spawnflags", 0 ) & 1) == 0), ("Mins", V3( pmin )), ("Maxs", V3( pmax )),
						("Density", (int)BN( "density", 2 )), ("Frequency", BN( "frequency", 2 )), ("Current", BN( "current", 0 )), ("Yaw", ang.Y), ("SpriteSize", (float)Math.Max( bubble.W, bubble.H )) ) );
					AddComponent( bgo, Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", 500), ("Lifetime", 30), ("StartVelocity", 0), ("ApplyColor", false), ("ApplyAlpha", false),
						("ApplyShape", false), ("Collision", false) ) );
					AddComponent( bgo, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( bubble.Png )), ("Scale", 1), ("Additive", false), ("Lighting", false),
						("Shadows", false), ("Opaque", false), ("FogStrength", 1) ) );
					if ( K( "parentname" ) is { Length: > 0 } bubbleParent ) parented.Add( (bgo, bubbleParent, origin) );
					AddChild( effectsGo, bgo );
					particleCount++;
					continue;
				}
				if ( cls == "env_embers" && mats.SpriteTexture( "particle/fire", true ) is { } ember )
				{
					// glowing specks that drift one way out of a box, shrinking and fading as they go (C_Embers)
					float EN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
					var pm = world.Models[mi]; var pmin = pm.Mins; var pmax = pm.Maxs;
					if ( IsCentered( world, mi ) ) { pmin += origin; pmax += origin; }
					float rate = EN( "density", 50 ), life = EN( "lifetime", 4 ), speed = EN( "speed", 32 );
					if ( rate <= 0 || life <= 0 ) continue;
					var way = Vector3.Transform( Vector3.UnitX, FromAngles( ang.X, ang.Y, ang.Z ) ) * speed;
					JsonNode Drift( float v ) => new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Seed", ["Constants"] = $"{F( v - speed / 8 )},{F( v + speed / 8 )},0,0" };
					var tint = ParseVec( K( "rendercolor" ) ?? "255 255 255" ) / 255f;
					var ego = GameObject( name, (pmin + pmax) / 2, Quaternion.Identity );
					AddComponent( ego, Component( "Sandbox.ParticleEffect", ("__version", 3), ("MaxParticles", (int)Math.Clamp( rate * life * 1.1f, 10, 20000 )), ("Lifetime", life),
						("InitialVelocity", new JsonObject { ["X"] = Drift( way.X ), ["Y"] = Drift( way.Y ), ["Z"] = Drift( way.Z ) }), ("StartVelocity", 0),
						// each between three quarters and all of the colour
						("ApplyColor", true), ("ApplyAlpha", true), ("Alpha", OverLife( t => 1 - t, 1 )), ("Tint", $"{F( tint.X )},{F( tint.Y )},{F( tint.Z )},1"),
						("Brightness", new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Seed", ["Constants"] = "0.75,1,0,0" }),
						("ApplyShape", true), ("InitialScale", 1), ("Scale", OverLife( t => 1 - t, 1 )), ("Collision", false) ) );
					AddComponent( ego, Component( "Sandbox.ParticleBoxEmitter", ("Loop", true), ("Duration", 10), ("Burst", 0), ("Rate", rate), ("Size", V3( pmax - pmin )) ) );
					AddComponent( ego, Component( "Sandbox.ParticleSpriteRenderer", ("__version", 2), ("Sprite", SpriteJson( ember.Png )), ("Scale", 1), ("Additive", true), ("Lighting", false),
						("Shadows", false), ("Opaque", false), ("FogStrength", 1) ) );
					// with a name it waits to be used, unless spawnflag 1 has it start on
					var emberName = K( "targetname" ) ?? "";
					if ( emberName != "" ) AddComponent( ego, Component( "MpPrtRenderToggle", ("TargetName", emberName), ("StartOn", ((int)EN( "spawnflags", 0 ) & 1) != 0) ) );
					if ( K( "parentname" ) is { Length: > 0 } emberParent ) parented.Add( (ego, emberParent, origin) );
					AddChild( effectsGo, ego );
					particleCount++;
					continue;
				}
				if ( cls is "trigger_multiple" or "trigger_once" or "trigger_teleport" or "trigger_hurt" )
				{
					// a touch volume that fires outputs, e.g. "door,Open" when someone walks up to a door
					float TN( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
					var tm = world.Models[mi];
					var tmin = tm.Mins; var tmax = tm.Maxs;
					if ( IsCentered( world, mi ) ) { tmin += origin; tmax += origin; }
					var tgo = GameObject( name, (tmin + tmax) / 2, Quaternion.Identity );
					AddComponent( tgo, Component( "MpPrtTrigger",
						("TargetName", K( "targetname" ) ?? ""),
						("Extents", V3( (tmax - tmin) / 2 )),
						("Shape", TriggerShape( world, mi )),
						("Wait", cls == "trigger_once" ? -1 : TN( "wait", 1 )),
						("TeleportTo", cls == "trigger_teleport" ? K( "target" ) ?? "" : ""),
						("Landmark", cls == "trigger_teleport" ? K( "landmark" ) ?? "" : ""),
						("Disabled", TN( "StartDisabled", 0 ) != 0),
						("Damage", cls == "trigger_hurt" ? TN( "damage", 10 ) : 0),
						("OnTrigger", Outputs( e, "OnTrigger" )),
						("OnStartTouch", Outputs( e, "OnStartTouch" )),
						("OnStartTouchAll", Outputs( e, "OnStartTouchAll" )),
						("OnEndTouch", Outputs( e, "OnEndTouch" )),
						("OnEndTouchAll", Outputs( e, "OnEndTouchAll" )) ) );
					AddChild( entGo, tgo );
					behaviours++;
					continue;
				}
				var invisible = cls.StartsWith( "trigger_" ) || cls is "func_areaportal" or "func_areaportalwindow" or "func_occluder" or "func_viscluster"
					or "func_clip_vphysics" or "func_buyzone" or "func_bomb_target" or "func_hostage_rescue" or "func_ladder" or "func_precipitation" or "func_dustmotes" or "func_dustcloud" or "func_smokevolume"
					|| cls.StartsWith( "env_" )
					|| K( "rendermode" ) == "10";
				if ( cls is "func_areaportal" or "func_areaportalwindow" ) thresholdBoxes.Add( (world.Models[mi].Mins, world.Models[mi].Maxs, cls) );
				// an occluder only saves drawing what is behind a wall, which s&box works out by itself for everything
				if ( cls is "func_areaportal" or "func_areaportalwindow" or "func_occluder" ) { handled++; continue; }
				if ( invisible ) { skipped[cls] = skipped.GetValueOrDefault( cls ) + 1; continue; }
				var go = GameObject( name, origin, Quaternion.Identity, cls ); // brush entity "angles" are a move direction, not a rotation
				// entities players walk through: func_illusionary, and func_brush set to never be solid
				var nonSolid = cls == "func_illusionary" || (cls is "func_brush" or "func_wall_toggle" && (K( "Solidity" ) ?? K( "solidity" )) == "1");
				var behaviour = EntityBehaviour( cls, e, world.Models[mi], sounds );
				var rides = Rides( K( "parentname" ) );
				// rotating brush models are stored around their origin; others are in world space
				var shift = origin != Vector3.Zero && world.Models[mi].Origin == Vector3.Zero && !IsCentered( world, mi );
				// with GMod's lighting: draw the model's compiled faces, which carry its baked lightmap, and keep the brushes for collision
				var faceLit = lightmapMeshes is not null;
				List<Poly>? drawnFaces = null;
				// its render mode and amount make it part transparent
				var blends = K( "rendermode" ) is { } blendMode && blendMode != "0" && float.TryParse( K( "renderamt" ), Inv, out var blendAmt ) && blendAmt < 255;
				if ( faceLit )
				{
					var fpolys = new List<Poly>();
					for ( var fi = world.Models[mi].FirstFace; fi < world.Models[mi].FirstFace + world.Models[mi].NumFaces && fi < world.Faces.Length; fi++ )
					{
						var face = world.Faces[fi];
						if ( face.DispInfo >= 0 || MaterialConverter.IsSkippedFace( world.MaterialOf( face.TexInfo ) ) ) continue;
						var pts = world.FaceVertices( fi );
						if ( pts.Count < 3 ) continue;
						if ( MathF.Sign( Vector3.Dot( Newell( pts ), world.Planes[face.Plane].Normal ) ) != brushWinding ) pts.Reverse();
						var poly = BrushGeometry.MakePoly( world, face.TexInfo, pts );
						poly.PlaneIndex = face.Plane;
						poly.LightFace = fi;
						if ( Invisible( mats.Get( poly.Material ) ) ) continue;
						if ( blends ) poly.Material += MaterialConverter.BlendMark;
						poly.UvPoints = [.. poly.Points];
						if ( shift ) for ( var i = 0; i < poly.Points.Count; i++ ) poly.Points[i] -= origin;
						fpolys.Add( poly );
					}
					// s&box draws a lightmapped mesh as static (MeshComponent: IsStatic when it has lightmap textures), so it
					// wouldn't follow a moving door: what moves is lit by GMod's ambient probes instead
					var moves = rides || behaviour?["__type"]?.GetValue<string>() is "MpPrtMover" or "MpPrtDoorRotating" or "MpPrtButton" or "MpPrtAnimProp" or "MpPrtTrain";
					var vis = gmod is not null ? GmodFaces( "faces", fpolys, Vector3.Zero ) : BrushObject( "faces", fpolys, mats, false, relativeTo: Vector3.Zero, isStatic: behaviour is null && !rides, lightmapScale: moves ? 0 : 1, separate: true, noCollision: true );
					if ( moves && fpolys.Count > 0 )
					{
						var fp = fpolys.SelectMany( q => q.Points ).ToList();
						moverCentres.Add( origin + (fp.Aggregate( Vector3.Min ) + fp.Aggregate( Vector3.Max )) / 2 );
						// a sliding door or a button keeps the lightmap it has in GMod
						var type = behaviour?["__type"]?.GetValue<string>();
						if ( gmod is null && type is ("MpPrtMover" or "MpPrtButton") && !rides )
						{
							Vector3 from = Vector3.Zero, to = Vector3.Zero;
							if ( type == "MpPrtMover" )
							{
								var way = Vector3.Normalize( ParseVec( behaviour!["MoveDirection"]!.GetValue<string>().Replace( ',', ' ' ) ) ) * behaviour["Distance"]!.GetValue<float>();
								// a door is closed in the map, a func_movelinear is where it starts
								var placed = behaviour["PlacedClosed"]!.GetValue<bool>() ? 0 : behaviour["StartPosition"]!.GetValue<float>();
								from = way * -placed; to = way * (1 - placed);
							}
							bakedMovers.Add( new BakedMover( origin, from, to, fpolys ) );
						}
					}
					if ( vis is not null ) { AddChild( go, vis ); drawnFaces = fpolys; }
				}
				if ( behaviour?["__type"]?.GetValue<string>() is "MpPrtMover" or "MpPrtDoorRotating" or "MpPrtTrain" )
				{
					var mm = world.Models[mi];
					var off = origin != Vector3.Zero && IsCentered( world, mi ) ? origin : Vector3.Zero;
					thresholdBoxes.Add( (mm.Mins + off, mm.Maxs + off, cls) );
				}
				foreach ( var bi in world.ModelBrushes( mi ) )
				{
					var polys = BrushGeometry.Brush( world, bi, s => !MaterialConverter.IsSkippedFace( world.MaterialOf( world.BrushSides[s].TexInfo ) ) );
					if ( shift ) foreach ( var p in polys ) for ( var i = 0; i < p.Points.Count; i++ ) p.Points[i] -= origin;
					if ( blends && !faceLit ) foreach ( var p in polys ) p.Material += MaterialConverter.BlendMark;
					if ( nonSolid && faceLit ) continue;
					var child = BrushObject( $"brush_{bi}", polys, mats, false, relativeTo: Vector3.Zero, isStatic: behaviour is null && !rides, collisionOnly: faceLit, noCollision: nonSolid );
					if ( child is null ) continue;
					if ( behaviour is not null ) AddComponent( child, Component( "MpPrtPressRelay" ) );
					AddChild( go, child );
				}
				if ( ((JsonArray)go["Children"]!).Count == 0 ) continue;
				if ( RenderColor( K ) is { } brushTint ) TintMeshes( go, brushTint );
				// func_brush and friends: switched on and off by outputs (walls, force fields, hangar doors)
				if ( behaviour is null && cls is "func_brush" or "func_wall_toggle" or "func_illusionary" && (K( "targetname" ) is { Length: > 0 } || K( "StartDisabled" ) == "1") )
					behaviour = Component( "MpPrtBrush", ("TargetName", K( "targetname" ) ?? ""), ("StartDisabled", K( "StartDisabled" ) == "1" || (cls == "func_wall_toggle" && ((int.TryParse( K( "spawnflags" ), out var wtf ) ? wtf : 0) & 1) != 0)) );
				if ( behaviour is not null ) { AddComponent( go, behaviour ); behaviours++; }
				var stands = origin != Vector3.Zero && IsCentered( world, mi ) ? origin : Vector3.Zero;
				Vector3 boxMins = world.Models[mi].Mins + stands, boxMaxs = world.Models[mi].Maxs + stands;
				if ( K( "targetname" ) is { Length: > 0 } fwName && fadeWindows.TryGetValue( fwName, out var fw ) )
				{
					AddComponent( go, Component( "MpPrtFadeBrush", ("FadeStart", fw.Start), ("FadeEnd", fw.End), ("TranslucencyLimit", fw.Limit), ("TargetName", fwName),
						("BoxMins", V3( boxMins - origin )), ("BoxMaxs", V3( boxMaxs - origin ))) );
					fading.Add( (go, boxMins, boxMaxs, fwName) );
				}
				else if ( drawnFaces is not null && behaviour?["__type"]?.GetValue<string>() is null or "MpPrtBrush" && K( "parentname" ) is not { Length: > 0 } )
					glassy.Add( (go, boxMins, boxMaxs, drawnFaces!) );
				if ( K( "parentname" ) is { Length: > 0 } parent ) parented.Add( (go, parent, origin) );
				if ( K( "targetname" ) is { Length: > 0 } tname2 ) named[tname2] = (go, origin);
				AddChild( entGo, go );
				continue;
			}
			if ( cls.StartsWith( "prop_" ) && K( "model" ) is { Length: > 0 } mdlName && mdlName.EndsWith( ".mdl", StringComparison.OrdinalIgnoreCase ) )
			{
				var physics = cls.StartsWith( "prop_physics" );
				var skinNo = int.TryParse( K( "skin" ), out var sk ) ? sk : 0;
				dynProps.Add( (origin, FromAngles( ang.X, ang.Y, ang.Z ), mdlName, float.TryParse( K( "modelscale" ), Inv, out var dps ) && dps > 0.01f ? dps : 1,
					K( "lightingorigin" ) is { Length: > 0 } lo && originOfName.TryGetValue( lo, out var loPos ) ? loPos : null,
					null, physics || cls == "prop_door_rotating" || Rides( K( "parentname" ) )) );
				if ( cls.StartsWith( "prop_dynamic" ) && (K( "DefaultAnim" ) is { Length: > 0 } || (K( "targetname" ) is { Length: > 0 } tnA && animTargets.Contains( tnA ))) )
				{
					var am = models.GetAnimated( mdlName, skinNo, animNames );
					if ( am is not null )
					{
						dynProps[^1] = dynProps[^1] with { Moves = true };
						var ago = AnimatedProp( name, origin, FromAngles( ang.X, ang.Y, ang.Z ), am, K( "DefaultAnim" ) ?? "", K( "solid" ) != "0", K( "targetname" ) ?? "", Outputs( e, "OnAnimationDone" ),
							( part, facing ) => EnvGroup( part, IllumAt( mdlName, origin, FromAngles( ang.X, ang.Y, ang.Z ), float.TryParse( K( "modelscale" ), Inv, out var igs ) && igs > 0.01f ? igs : 1 ), facing ),
							( bone, at, turned, sc ) => gmod?.Model( mdlName, skinNo, origin + Vector3.Transform( at * sc, FromAngles( ang.X, ang.Y, ang.Z ) ), Quaternion.Normalize( FromAngles( ang.X, ang.Y, ang.Z ) * turned ), sc, dynProps[^1].LightAt,
								tint: RenderColor( K ) ?? "1,1,1,1", bone: bone, whole: (origin, FromAngles( ang.X, ang.Y, ang.Z )) ),
							float.TryParse( K( "modelscale" ), Inv, out var asc ) && asc > 0.01f ? asc : 1 );
						var ascale = float.TryParse( K( "modelscale" ), Inv, out var ams ) && ams > 0.01f ? ams : 1;
						if ( ascale != 1 ) ago["Scale"] = $"{F( ascale )},{F( ascale )},{F( ascale )}";
						if ( K( "parentname" ) is { Length: > 0 } app ) parented.Add( (ago, app, origin) );
						if ( K( "targetname" ) is { Length: > 0 } atn ) named[atn] = (ago, origin);
						AddChild( entGo, ago );
						propCount++; behaviours++;
						continue;
					}
				}
				var vmdl = models.Get( mdlName, physics, skinNo );
				dynProps[^1] = dynProps[^1] with { Vmdl = vmdl };
				if ( vmdl is null ) { skipped[cls + " (model missing)"] = skipped.GetValueOrDefault( cls + " (model missing)" ) + 1; continue; }
				var go = GameObject( name, origin, FromAngles( ang.X, ang.Y, ang.Z ), cls );
				var scale = float.TryParse( K( "modelscale" ), Inv, out var ms ) && ms > 0.01f ? ms : 1;
				var drawVmdl = !physics && cls != "prop_door_rotating" && K( "parentname" ) is not { Length: > 0 } && !InSky( origin + new Vector3( 0, 0, 4 ) )
					? PvsModel( vmdl, origin, FromAngles( ang.X, ang.Y, ang.Z ), scale, mdlName, skinNo ) : vmdl;
				if ( scale != 1 ) go["Scale"] = $"{F( scale )},{F( scale )},{F( scale )}";
				var solid = K( "solid" ) != "0";
				// what gets carried about is lit by the room it is in, like the players
				if ( !physics && gmod?.Model( mdlName, skinNo, origin, FromAngles( ang.X, ang.Y, ang.Z ), scale, dynProps[^1].LightAt, tint: RenderColor( K ) ?? "1,1,1,1" ) is { } inGmod ) AddComponents( go, inGmod );
				else AddComponent( go, Component( "Sandbox.ModelRenderer", ("Model", drawVmdl), ("RenderType", "On"), ("Tint", RenderColor( K ) ?? "1,1,1,1"), ("MaterialGroup", EnvGroup( drawVmdl, IllumAt( mdlName, origin, FromAngles( ang.X, ang.Y, ang.Z ), scale ) )) ) );
				if ( solid ) AddComponent( go, Component( "Sandbox.ModelCollider", ("Model", vmdl), ("Static", !physics && cls != "prop_door_rotating" && !Rides( K( "parentname" ) )), ("IsTrigger", false) ) );
				if ( physics ) AddComponent( go, Component( "Sandbox.Rigidbody", ("Gravity", true), ("MotionEnabled", true), ("StartAsleep", true) ) );
				// GMod hides a prop beyond the distance its map maker gave it
				if ( float.TryParse( K( "fademaxdist" ), Inv, out var fadeMax ) && fadeMax > 0 )
					AddComponent( go, Component( "MpPrtFadeDistance", ("Distance", fadeMax) ) );
				if ( cls == "prop_vehicle_prisoner_pod" )
				{
					AddComponent( go, Pod( scan, mdlName, FromAngles( ang.X, ang.Y, ang.Z ), K, e ) );
					behaviours++;
				}
				else if ( cls != "prop_door_rotating" && K( "targetname" ) is { Length: > 0 } propTn )
					AddComponent( go, Component( "MpPrtBrush", ("TargetName", propTn), ("StartDisabled", K( "StartDisabled" ) == "1") ) );
				if ( cls == "prop_door_rotating" )
				{
					float N( string key, float def ) => float.TryParse( K( key ), Inv, out var f ) ? f : def;
					var flags = (int)N( "spawnflags", 0 );
					var doorSounds = sounds.DoorSounds( Paths.Norm( mdlName ), skinNo, K );
					// NPCs open these themselves, so their paths lead through them (MpPrtNavigation)
					if ( (flags & 2048) == 0 ) go["Tags"] = "nonav";
					AddComponent( go, Component( "MpPrtDoorRotating",
						("TargetName", K( "targetname" ) ?? ""),
						("Distance", N( "distance", 90 )),
						("Speed", N( "speed", 100 )),
						("Wait", N( "returndelay", -1 )),
						("Locked", (flags & 2048) != 0),
						("UseOpens", (flags & 32768) == 0),
						("OpenDirection", (int)N( "opendir", 0 )),
						("Slave", K( "slavename" ) ?? ""),
						("MoveSound", doorSounds.Move),
						("OpenSound", doorSounds.Open),
						("CloseSound", doorSounds.Close),
						("LockedSound", doorSounds.Locked),
						("OnOpen", Outputs( e, "OnOpen" )),
						("OnClose", Outputs( e, "OnClose" )) ) );
					behaviours++;
				}
				if ( K( "parentname" ) is { Length: > 0 } pp ) parented.Add( (go, pp, origin) );
				if ( K( "targetname" ) is { Length: > 0 } ptn ) named[ptn] = (go, origin);
				AddChild( entGo, go );
				propCount++;
				continue;
			}
			// lua_run: covered when every output that ran it became direct inputs
			if ( cls == "lua_run" && luaInputs > 0 && !ents.Any( x => x.Any( kv => kv.Key.StartsWith( "On", StringComparison.OrdinalIgnoreCase )
				&& kv.Value.Any( v => v.Split( '\u001b', ',' )[0].Trim().Equals( K( "targetname" ), StringComparison.OrdinalIgnoreCase ) ) ) ) ) { handled++; continue; }
			// a marker nothing can refer to, or orders for no NPC: they do nothing in Source either
			if ( (cls == "info_target" && K( "targetname" ) is not { Length: > 0 }) || (cls.StartsWith( "ai_goal_" ) && K( "actor" ) is not { Length: > 0 }) ) { handled++; continue; }
			if ( cls is "func_areaportal" or "func_areaportalwindow" or "func_occluder" or "sky_camera" or "shadow_control" or "water_lod_control" or "env_tonemap_controller" or "info_ladder_dismount" or "info_node" or "info_node_hint" or "info_node_air"
				or "info_node_air_hint" or "info_node_climb" or "info_node_link" or "info_node_link_controller" or "info_hint" ) { handled++; continue; }
			skipped[cls] = skipped.GetValueOrDefault( cls ) + 1;
		}
		// FireUser1..4 inputs: every runtime entity carries its OnUser outputs
		var userOuts = new Dictionary<string, string[]>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e0 in ents )
		{
			if ( !e0.TryGetValue( "targetname", out var tnl ) || tnl.Count == 0 ) continue;
			var outs = new[] { Outputs( e0, "OnUser1" ), Outputs( e0, "OnUser2" ), Outputs( e0, "OnUser3" ), Outputs( e0, "OnUser4" ) };
			if ( outs.Any( o => o.Length > 0 ) ) userOuts[tnl[0]] = outs;
		}
		void AddUser( JsonObject g )
		{
			if ( g["Components"] is JsonArray cs )
				foreach ( var c in cs.OfType<JsonObject>() )
					if ( c["__type"]?.GetValue<string>() is { } ty && ty.StartsWith( "MpPrt" ) && c["TargetName"]?.GetValue<string>() is { Length: > 0 } ctn && userOuts.TryGetValue( ctn, out var uo ) )
						for ( var u = 0; u < 4; u++ ) c[$"OnUser{u + 1}"] = uo[u];
			if ( g["Children"] is JsonArray ks ) foreach ( var k in ks.OfType<JsonObject>() ) AddUser( k );
		}
		AddUser( entGo );
		// parentname: brush entities that ride on another one (a button on an elevator)
		foreach ( var (go, parent, org) in parented )
		{
			if ( !named.TryGetValue( parent, out var p ) || ReferenceEquals( p.Go, go ) ) continue;
			((JsonArray)entGo["Children"]!).Remove( go );
			go["Position"] = V3( org - p.Origin );
			AddChild( p.Go, go );
		}
		w( $"  {behaviours} doors, elevators and buttons made interactive" );

		var lightsGo = GameObject( "Lights", Vector3.Zero, Quaternion.Identity );
		var ambient = world.Lights.FirstOrDefault( l => l.Type == 5 );
		var lightCount = 0;
		// lights the map switches on and off: GMod keeps them out of the main lightmap (their own light style), so
		// here they are realtime lights with a switch, named after their entity
		var namedLights = ents.Where( e => e.TryGetValue( "classname", out var c ) && c.Count > 0 && c[0] is "light" or "light_spot"
			&& e.TryGetValue( "targetname", out var t ) && t.Count > 0 && t[0].Length > 0 ).ToList();
		var switched = 0; var bakedSwitchable = 0;
		foreach ( var l in world.Lights )
		{
			var go = WorldLightObject( l, ambient );
			if ( go is null ) continue;
			// the light of the map's compiled lights is in what the compiler stored for every surface and prop, and in the ambient
			// probes for players: only lights that get switched on later are lights of s&box's
			if ( gmod is not null && l.Style == 0 ) { lightCount++; continue; }
			if ( l.Style != 0 )
			{
				var src = namedLights.FirstOrDefault( e => Vector3.Distance( ParseVec( e["origin"][0] ), l.Origin ) < 2 );
				if ( src is not null )
				{
					var sf = src.TryGetValue( "spawnflags", out var sfv ) && int.TryParse( sfv[0], out var sfi ) ? sfi : 0;
					go["Name"] = $"{src["classname"][0]} ({src["targetname"][0]})";
					var startOn = (sf & 1) == 0;
					AddComponent( go, Component( "MpPrtLight", ("TargetName", src["targetname"][0]), ("StartOn", startOn), ("Style", 0), ("Folder", ""), ("Stamp", "") ) );
					AddChild( lightsGo, go );
					switched++;
					if ( startOn && lightmapMeshes is not null && gmLight is { HasData: true } )
					{
						// GMod draws the light's own lightmap style (with its bounced light) while it's on: that goes into the
						// baked lightmap, and the realtime light only lights props and players, as the baked lights do
						gmLight.OnStyles.Add( l.Style );
						if ( gmod is not null )
						{
							var lamps = (JsonArray)go["Components"]!;
							gmod.Switch( lamps.OfType<JsonObject>().First( c => c["__type"]!.GetValue<string>() == "MpPrtLight" ), l.Style );
							foreach ( var lamp in lamps.OfType<JsonObject>().Where( c => c["__type"]!.GetValue<string>().StartsWith( "Sandbox." ) ).ToList() ) lamps.Remove( lamp );
						}
						else foreach ( var comp in (JsonArray)go["Components"]! ) comp!["BakeLightIndex"] = lightCount % 255;
						lightCount++;
						bakedSwitchable++;
					}
					else foreach ( var comp in (JsonArray)go["Components"]! ) { comp!["Shadows"] = true; }
					continue;
				}
			}
			// GMod's lightmap already holds these lights: mark them baked so s&box doesn't add them again on lightmapped
			// surfaces (their strengths there are zero); they still light props and players
			// (every baked light's strength is zero in the lightmap, so lights past 255 can share an index)
			if ( lightmapMeshes is not null )
				foreach ( var comp in (JsonArray)go["Components"]! ) comp!["BakeLightIndex"] = lightCount % 255;
			AddChild( lightsGo, go );
			lightCount++;
		}
		roots.Add( (JsonNode)lightsGo );
		if ( switched > 0 ) w( $"  {switched} switchable lights ({bakedSwitchable} start on: their GMod light style is in the lightmap)" );
		if ( decalCount > 0 ) roots.Add( (JsonNode)decalsGo );
		w( $"  {decalCount} decals" );

		// ---- overlays (info_overlay: decals like road and helipad markings, baked into the map)
		var overlayGo = GameObject( "Overlays", Vector3.Zero, Quaternion.Identity );
		var overlayCount = 0;
		foreach ( var ov in world.Overlays )
		{
			if ( ov.TexInfo < 0 || ov.TexInfo >= world.TexInfos.Length ) continue;
			var mat = world.MaterialOf( ov.TexInfo );
			var n = Vector3.Normalize( ov.Normal );
			var bu = ov.BasisU.LengthSquared() > 1e-6f ? Vector3.Normalize( ov.BasisU ) : Vector3.UnitX;
			var bv = Vector3.Normalize( Vector3.Cross( n, bu ) );
			var lift = n * 0.5f;
			var pts = ov.UvPoints.Select( p => ov.Origin + p.X * bu + p.Y * bv + lift ).ToList();
			var uvs = new List<Vector3> { new( ov.U0, ov.V0, 0 ), new( ov.U0, ov.V1, 0 ), new( ov.U1, ov.V1, 0 ), new( ov.U1, ov.V0, 0 ) };
			var normal = Vector3.Cross( pts[1] - pts[0], pts[2] - pts[0] );
			if ( Vector3.Dot( normal, n ) < 0 ) { pts.Reverse(); uvs.Reverse(); }
			if ( InSky( ov.Origin + n * 4 ) && SkyHidden( ov.Origin, n ) ) continue;
			// like a decal, an overlay changes the colour of the surface under it: a rectangular one becomes a projected decal
			if ( !InSky( ov.Origin + n * 4 ) && OverlayRect( ov, bu, bv ) is { } rect
				&& ProjectedDecal( "overlay " + Path.GetFileName( mat ), mat, ov.Origin + rect.Center.X * bu + rect.Center.Y * bv, n, bu, bv, rect.Size.X, rect.Size.Y, mats,
					(ov.U0, ov.U1, ov.V0, ov.V1) ) is { } od )
			{
				AddChild( overlayGo, od );
				overlayCount++;
				continue;
			}
			var ovFace = SurfaceFaceAt( world, ov.Origin );
			var poly = new Poly { Points = pts, Material = mat, UAxis = Vector3.UnitX, VAxis = Vector3.UnitY, Scale = Vector2.One, Offset = Vector2.Zero, TexWidth = 1, TexHeight = 1, UvPoints = uvs,
				LightFace = ovFace, PlaneIndex = ovFace >= 0 ? world.Faces[ovFace].Plane : -1, LightPoints = pts.Select( q => q - lift ).ToList() };
			var go = SurfaceMarkObject( "overlay " + Path.GetFileName( mat ), poly, mats, true );
			if ( go is null ) continue;
			AddChild( InSky( ov.Origin + n * 4 ) ? sky3d : overlayGo, go );
			overlayCount++;
		}
		roots.Add( (JsonNode)overlayGo );

		// leaf ambient cubes light everything else (moving props, players), in the lighting space the map's lightmaps use.
		// A map compiled with only one of them gets the other, scaled to match its static props' own lighting.
		var leafAmb = gmLight is { HasData: true } ? LeafAmbient.Load( bsp, world, gmLight.Hdr ) : null;

		// ---- static props
		var propsGo = GameObject( "Static Props", Vector3.Zero, Quaternion.Identity );
		var staticProps = 0; var staticMissing = 0;
		var propLight = new List<(Vector3 Mins, Vector3 Maxs, Vector3[] Cube)>();
		var propCentres = new List<Vector3>(); // of propLight: the centre of the box s&box draws
		var unlitProps = new Dictionary<string, int>();
		int bumpedProps = 0, piecedProps = 0, pieceCount = 0;
		foreach ( var sp in bsp.StaticPropInstances() )
		{
			var vmdl = models.Get( sp.Model, false, sp.Skin );
			if ( vmdl is null ) { staticMissing++; continue; }
			if ( InSky( sp.Origin + new Vector3( 0, 0, 4 ) ) )
			{
				vmdl = SkyModel( vmdl, sp.Origin, FromAngles( sp.Angles.X, sp.Angles.Y, sp.Angles.Z ), sp.Scale, sp.Model, sp.Skin );
				if ( vmdl.Length == 0 ) continue;
			}
			else vmdl = PvsModel( vmdl, sp.Origin, FromAngles( sp.Angles.X, sp.Angles.Y, sp.Angles.Z ), sp.Scale, sp.Model, sp.Skin );
			var go = GameObject( Path.GetFileNameWithoutExtension( sp.Model ), sp.Origin, FromAngles( sp.Angles.X, sp.Angles.Y, sp.Angles.Z ) );
			if ( sp.Scale != 1 ) go["Scale"] = $"{F( sp.Scale )},{F( sp.Scale )},{F( sp.Scale )}";
			var spRot = FromAngles( sp.Angles.X, sp.Angles.Y, sp.Angles.Z );
			var propInSky = InSky( sp.Origin + new Vector3( 0, 0, 4 ) );
			if ( !propInSky && sp.Leaves.Any( l => world.LeafCluster( l ) >= 0 ) )
			{
				go["Name"] = $"{Path.GetFileNameWithoutExtension( sp.Model ).Replace( ' ', '_' )}_{sp.Index}";
				drawnParts.Add( (go["Name"]!.GetValue<string>(), sp.Leaves.Select( world.LeafCluster ).ToList()) );
			}
			// GMod lights static props with vrad's per-vertex colours (sp_N.vhv in the map), not the world's lightmaps. The
			// engine can't use them with a normal map: it lights those props like any other model
			var bumped = leafAmb is not null && models.UsesNormalMap( sp.Model );
			var vhv = gmLight is { HasData: true } && (!propInSky || gmod is not null) ? (gmLight.Hdr ? scan.Read( $"sp_hdr_{sp.Index}.vhv" ) : null) ?? scan.Read( $"sp_{sp.Index}.vhv" ) : null;
			if ( gmod?.Model( sp.Model, sp.Skin, sp.Origin, spRot, sp.Scale, sp.LightAt, vhv ) is { } inGmod )
			{
				AddComponents( go, inGmod );
				if ( sp.Solid != 0 && !propInSky ) AddComponent( go, Component( "Sandbox.ModelCollider", ("Model", vmdl), ("Static", true), ("IsTrigger", false) ) );
				AddChild( propInSky ? sky3d : propsGo, go );
				staticProps++;
				continue;
			}
			var vertexLight = vhv is not null && !bumped ? models.StaticLighting( sp.Model, vhv ) : null;
			var parts = vertexLight is not null ? models.Pieces( vmdl, sp.Scale ) : [];
			if ( parts.Count == 0 ) AddComponent( go, Component( "Sandbox.ModelRenderer", ("Model", vmdl), ("RenderType", "On"), ("Tint", "1,1,1,1"), ("MaterialGroup", EnvGroup( vmdl, IllumAt( sp.Model, sp.Origin, spRot, sp.Scale ) )) ) );
			else piecedProps++;
			foreach ( var part in parts )
			{
				var pgo = GameObject( Path.GetFileNameWithoutExtension( part.Vmdl ), Vector3.Zero, Quaternion.Identity );
				AddComponent( pgo, Component( "Sandbox.ModelRenderer", ("Model", part.Vmdl), ("RenderType", "On"), ("Tint", "1,1,1,1"), ("MaterialGroup", EnvGroup( part.Vmdl, IllumAt( sp.Model, sp.Origin, spRot, sp.Scale ) )) ) );
				AddChild( go, pgo );
				if ( models.Shape( part.Vmdl ) is not { } partShape ) continue;
				if ( (ModelConverter.LightCube( vertexLight!.Where( v => part.Points.Contains( ModelConverter.PointKey( v.P ) ) ), spRot, sp.Origin, sp.Scale )
					?? ModelConverter.LightCube( vertexLight!, spRot, sp.Origin, sp.Scale )) is not { } pc ) continue;
				propLight.Add( pc );
				propCentres.Add( sp.Origin + Vector3.Transform( partShape.Center * sp.Scale, spRot ) );
				pieceCount++;
			}
			if ( sp.Solid != 0 && !propInSky ) AddComponent( go, Component( "Sandbox.ModelCollider", ("Model", vmdl), ("Static", true), ("IsTrigger", false) ) );
			AddChild( propInSky ? sky3d : propsGo, go );
			staticProps++;
			if ( gmLight is { HasData: true } && !propInSky && parts.Count == 0 )
			{
				if ( vertexLight is not null && ModelConverter.LightCube( vertexLight, spRot, sp.Origin, sp.Scale ) is { } pl )
				{
					propLight.Add( pl );
					propCentres.Add( models.Shape( vmdl ) is { } ps ? sp.Origin + Vector3.Transform( ps.Center * sp.Scale, spRot ) : (pl.Mins + pl.Maxs) / 2 );
				}
				else
				{
					if ( bumped ) bumpedProps++;
					else unlitProps[sp.Model] = unlitProps.GetValueOrDefault( sp.Model ) + 1 + (vhv is null ? 1000 : 0);
					dynProps.Add( (sp.Origin, spRot, sp.Model, sp.Scale, sp.LightAt, vmdl, false) );
				}
			}
		}
		roots.Add( (JsonNode)propsGo );
		// copies of shiny models' materials for the env_cubemap each one sits by
		foreach ( var (vmdl, groups) in envGroups ) models.SetMaterialGroups( vmdl, groups.Select( g => (g.Key, g.Value) ) );
		if ( envGroups.Count > 0 ) w( $"  cubemap reflections: {envGroups.Count} shiny models, {envGroups.Sum( g => g.Value.Count )} cubemap copies" );
		// the engine adds the map's compiled lights to models at run time on top of the leaf ambient (bounced light only)
		var mlights = gmLight is { HasData: true } ? BspWorld.ReadLights( bsp, gmLight.Hdr ? 54 : 15 ) : [];
		// a switchable light that starts off gives models nothing; it's a realtime light once the map turns it on
		mlights = mlights.Where( l => gmLight!.OnStyles.Contains( l.Style ) ).ToArray();
		var direct = mlights.Length > 0 ? new ModelLighting( world, mlights, gmLight!.Hdr ) : null;
		// each light the map can turn off, by itself: what players and moving things lose when it does
		var switchLights = gmod is null ? null : mlights.Where( l => l.Style >= GmodLighting.FirstSwitchable ).GroupBy( l => l.Style ).ToDictionary( g => g.Key, g => new ModelLighting( world, g.ToArray(), gmLight!.Hdr ) );
		foreach ( var rope in ropes )
		{
			if ( mats.RopeTexture( rope.Material ) is not { } rtex ) { skipped["rope (material missing)"] = skipped.GetValueOrDefault( "rope (material missing)" ) + 1; continue; }
			var pts = RopeShape.Settle( rope.Start, rope.End, rope.Slack, rope.Type, rope.Dangling );
			var along = new float[pts.Count];
			for ( var i = 1; i < pts.Count; i++ ) along[i] = along[i - 1] + Vector3.Distance( pts[i - 1], pts[i] );
			// the engine lights each node by its surroundings, never brighter than full, and the Cable shader takes its share
			var stops = new JsonArray();
			for ( var i = 0; i < pts.Count; i += pts.Count > 4 ? 3 : 1 )
			{
				var cube = new Vector3[6];
				var c = Vector3.One;
				if ( rtex.Light <= 0 ) c = Vector3.Zero;
				else if ( leafAmb is not null && leafAmb.Sample( pts[i], cube, 0 ) )
				{
					direct?.AddDirect( pts[i], cube, 0 );
					var sum = cube.Aggregate( Vector3.Zero, ( a, b ) => a + b );
					c = sum.LengthSquared() > 1e-10f ? Vector3.Normalize( sum ) * cube.Max( x => x.Length() ) : Vector3.Zero;
					c = Vector3.Min( c, Vector3.One ) * rtex.Light;
				}
				else c *= rtex.Light;
				string G( float v ) => F( MathF.Pow( MathF.Max( v, 0 ), 1 / 2.2f ) );
				stops.Add( new JsonObject { ["t"] = along[^1] > 0 ? along[i] / along[^1] : 0, ["c"] = $"{G( c.X )},{G( c.Y )},{G( c.Z )},1" } );
			}
			var line = GameObject( "rope", rope.Start, Quaternion.Identity );
			var points = new JsonArray();
			foreach ( var pt in pts ) points.Add( (JsonNode)$"{F( pt.X )},{F( pt.Y )},{F( pt.Z )}" );
			AddComponent( line, Component( "Sandbox.LineRenderer", ("UseVectorPoints", true), ("VectorPoints", points), ("Face", "Camera"), ("Additive", false), ("Opaque", !rtex.Holes),
				("Lighting", false), ("CastShadows", false), ("FogStrength", 1), ("StartCap", "None"), ("EndCap", "None"), ("SplineInterpolation", 1),
				("Color", new JsonObject { ["blend"] = "Linear", ["color"] = stops, ["alpha"] = new JsonArray() }),
				("Width", new JsonObject { ["rangey"] = $"0,{F( MathF.Max( rope.Width, 0.01f ) )}", ["frames"] = new JsonArray( new JsonObject { ["x"] = 0, ["y"] = 1, ["in"] = 0, ["out"] = 0, ["mode"] = "Mirrored" }, new JsonObject { ["x"] = 1, ["y"] = 1, ["in"] = 0, ["out"] = 0, ["mode"] = "Mirrored" } ) }),
				// Source repeats a rope's texture every (its length in pixels x TextureScale / 4) units
				("Texturing", new JsonObject { ["Texture"] = TextureJson( rtex.Png ), ["Material"] = null, ["WorldSpace"] = true, ["UnitsPerTexture"] = MathF.Max( 1, rtex.Length * MathF.Max( rope.TextureScale, 0.01f ) / 4 ),
					["Scale"] = 1, ["Offset"] = 0, ["Scroll"] = 0, ["FilterMode"] = "Bilinear", ["TextureAddressMode"] = "Wrap", ["Clamp"] = false }) ) );
			// two-node ropes are pulled straight and can't sway
			if ( !rope.NoWind && pts.Count > 2 && !InSky( rope.Start ) ) AddComponent( line, Component( "MpPrtRope", ("Slack", rope.Slack), ("Dangling", rope.Dangling) ) );
			AddChild( InSky( rope.Start ) ? sky3d : ropesGo, line );
		}
		// entities and lights in the skybox's room (its props, sprites, trains) are part of the skybox: scaled up with it
		var skyEnts = 0;
		foreach ( var grp in new[] { entGo, lightsGo } )
		{
			var kids = (JsonArray)grp["Children"]!;
			foreach ( var ch in kids.ToList() )
			{
				if ( ch is not JsonObject co || co["Position"]?.GetValue<string>() is not { } ps ) continue;
				var epos = ParseVec( ps.Replace( ',', ' ' ) );
				if ( !InSky( epos ) ) continue;
				// the sun lights the whole map wherever its entity stands (often in the skybox room): it stays in the world
				if ( co["Name"]?.GetValue<string>() == "Sun" ) continue;
				kids.Remove( co );
				var dp = dynProps.FindIndex( d => Vector3.Distance( d.Origin, epos ) < 0.5f );
				if ( dp >= 0 && co["Components"] is JsonArray ecs && ecs.OfType<JsonObject>().FirstOrDefault( c => c["__type"]?.GetValue<string>() == "Sandbox.ModelRenderer" ) is { } emr
					&& emr["Model"]?.GetValue<string>() is { } evm )
				{
					var cutModel = SkyModel( evm, epos, dynProps[dp].Rot, dynProps[dp].Scale, dynProps[dp].Model, 0 );
					if ( cutModel.Length == 0 ) continue;
					emr["Model"] = cutModel;
				}
				AddChild( sky3d, co );
				skyEnts++;
			}
		}
		if ( skyEnts > 0 ) w( $"  3D skybox: {skyEnts} entities and lights in the skybox's room" );
		if ( skyCutTris > 0 ) w( $"  3D skybox: {skyCutTris} model triangles cut away (inside the playable map once scaled)" );
		var skyChildren = ((JsonArray)sky3d["Children"]!).Count;
		// Source draws the 3D skybox in its own pass behind the world, seen through sky faces; s&box's Skybox3D does the
		// same with a scene of its own. The skybox room goes into <map>_skybox.scene, in its own (Source) units, and this
		// object places it: scale from sky_camera, position -origin x scale, as Source maps the camera into the skybox.
		JsonArray? skyRoots = null;
		if ( skyChildren > 0 )
		{
			skyRoots = new JsonArray();
			foreach ( var ch in ((JsonArray)sky3d["Children"]!).ToList() ) { ((JsonArray)sky3d["Children"]!).Remove( ch ); skyRoots.Add( ch ); }
			// the skybox scene has no lights of its own but what stands in its room: it sees the map's sun too
			if ( gmod is null ) foreach ( var lc in ((JsonArray)lightsGo["Children"]!).OfType<JsonObject>().Where( o => o["Name"]?.GetValue<string>() == "Sun" ).ToList() )
				skyRoots.Add( NewGuids( lc.DeepClone() ) );
			AddComponent( sky3d, Component( "Sandbox.Skybox3D", ("SkyboxScene", $"maps/{bsp.Name}/{bsp.Name}_skybox.scene") ) );
			roots.Add( (JsonNode)sky3d );
			// s&box draws the skybox in the map's own fog, scaled. A sky_camera with fog of its own gets it as an override (its
			// distances are in the map's units, as here); the component is off so that it leaves the map alone.
			string SkyKey( string k ) => skyCam!.TryGetValue( k, out var v ) && v.Count > 0 ? v[0].Trim() : "";
			string FogKey( string k ) => defaultFog is not null && defaultFog.TryGetValue( k, out var v ) && v.Count > 0 ? v[0].Trim() : "";
			var skyFogOn = SkyKey( "fogenable" ) == "1"; var mapFogOn = FogKey( "fogenable" ) == "1";
			if ( skyFogOn != mapFogOn || skyFogOn && new[] { "fogcolor", "fogstart", "fogend", "fogmaxdensity" }.Any( k => SkyKey( k ) != FogKey( k ) && (k != "fogmaxdensity" || SkyKey( k ) != "") ) )
			{
				float SkyNum( string k, float d ) => float.TryParse( SkyKey( k ), Inv, out var v ) ? v : d;
				var fc = ParseVec( SkyKey( "fogcolor" ) ) / 255f;
				var density = SkyNum( "fogmaxdensity", 1 );
				var skyFog = Component( "Sandbox.Fog",
					("FogEnabled", skyFogOn), ("DistanceEnabled", true), ("Mode", "Distance"), ("DistanceMetric", "ViewDepth"),
					("DistanceRange", $"{F( SkyNum( "fogstart", 0 ) )},{F( SkyNum( "fogend", 10000 ) )}"), ("FalloffExponent", 1),
					("MaximumOpacity", density > 0 ? Math.Clamp( density, 0, 1 ) : 1), ("HeightEnabled", false), ("ColorSource", "Constant"),
					("Color", $"{F( fc.X )},{F( fc.Y )},{F( fc.Z )},1"), ("DirectionalColorEnabled", false), ("SunLightingEnabled", false) );
				skyFog["__enabled"] = false;
				AddComponent( sky3d, skyFog );
				((JsonArray)sky3d["Components"]!).OfType<JsonObject>().First( c => c["__type"]!.GetValue<string>() == "Sandbox.Skybox3D" )["FogOverride"] = new JsonObject
				{
					["_type"] = "component", ["component_id"] = skyFog["__guid"]!.GetValue<string>(), ["go"] = sky3d["__guid"]!.GetValue<string>(), ["component_type"] = "Fog",
				};
				w( $"  3D skybox: its own fog ({(skyFogOn ? "on" : "off")})" );
			}
		}

		// ---- what never moves is static, like the BSP it came from: static lights are baked (GMod's vrad), and only
		// static geometry and props are in the bake. Moving entities (doors, elevators) stay dynamic.
		foreach ( var root in roots )
			if ( root is JsonObject ro && ro["Name"]?.GetValue<string>() is "World" or "World Faces" or "Displacements" or "Lights" or "Static Props" or "Decals" or "3D Skybox" )
				MarkStatic( ro );

		// ---- light probes for the lightmap bake: without a volume s&box fits one around everything, the 3D skybox included,
		// and fills it with millions of probes. This one covers the playable world only.
		var probeSize = Vector3.One * 1024;
		if ( playMin.X <= playMax.X )
		{
			playMin -= new Vector3( 64 ); playMax += new Vector3( 64 );
			probeSize = playMax - playMin;
			var probesGo = GameObject( "Light Probes", Vector3.Zero, Quaternion.Identity );
			AddComponent( probesGo, Component( "Sandbox.LightProbeVolume", ("Bounds", new JsonObject { ["Mins"] = V3( playMin ), ["Maxs"] = V3( playMax ) }), ("Priority", 0) ) );
			// one volume per prop that stays put, holding GMod's lighting of it: static props their own baked lighting, others the
			// engine's. s&box gives each object the one volume that holds its box's centre, so a prop's volume is only a speck
			// around that centre. A volume as big as the prop would also catch whatever stands inside its box: a doorframe's
			// light would replace the room's on the door in it, a lift shaft's on the lift.
			var sameCentre = 0;
			var propVols = new List<(string Name, Vector3 Centre, Vector3[] Cube)>();
			KeepInFront( fading, glassy, mats, gmLight, propVols );
			var propGrids = new List<AmbientProbes.PropGrid>();
			for ( var pi = 0; pi < propLight.Count; pi++ ) propVols.Add( ("prop_light", propCentres[pi], propLight[pi].Cube) );
			if ( propLight.Count > 0 ) w( $"  GMod static prop lighting: {propLight.Count - pieceCount + piecedProps} of {staticProps} props" + (piecedProps > 0 ? $", {piecedProps} big ones in {pieceCount} pieces" : "") );
			if ( bumpedProps > 0 ) w( $"  {bumpedProps} static props with normal maps are lit as models, as the engine does" );
			foreach ( var (m, n) in unlitProps ) w( $"    no GMod lighting: {m} x{n % 1000}" + (n >= 1000 ? " (no light file in the map)" : " (light file doesn't match the model)") );
			if ( Environment.GetEnvironmentVariable( "MP_PROBE" ) is { Length: > 0 } probeAt )
				foreach ( var pa in probeAt.Split( ';' ) )
				{
					var pp = ParseVec( pa ); var pc = new Vector3[6]; var pc2 = new Vector3[6];
					var okA = leafAmb?.Sample( pp, pc, 0 ) ?? false;
					direct?.AddDirect( pp, pc2, 0 );
					w( $"  probe {pa}: ambient({okA}) " + string.Join( " ", pc.Select( v => $"{v.X:0.###},{v.Y:0.###},{v.Z:0.###}" ) ) + " | direct " + string.Join( " ", pc2.Select( v => $"{v.X:0.###},{v.Y:0.###},{v.Z:0.###}" ) ) );
				}
			// static props' GMod lighting, for lighting what has none of its own when the map has no usable leaf ambient
			var staticLit = propLight.Select( p => (Center: (p.Mins + p.Maxs) / 2, Area: world.AreaAt( (p.Mins + p.Maxs) / 2 ), p.Cube) ).ToList();
			// check: static props' baked vertex lighting against what the engine would give a model at the same spot
			if ( staticLit.Count >= 8 && (leafAmb is not null || direct is not null) )
			{
				var ratios = new List<float>();
				var lc = new Vector3[6];
				foreach ( var q in staticLit.Take( 400 ) )
				{
					Array.Clear( lc );
					if ( leafAmb is not null && !leafAmb.Sample( q.Center, lc, 0 ) ) continue;
					direct?.AddDirect( q.Center, lc, 0 );
					float a = 0, b = 0;
					for ( var f = 0; f < 6; f++ ) { a += q.Cube[f].X + q.Cube[f].Y + q.Cube[f].Z; b += lc[f].X + lc[f].Y + lc[f].Z; }
					if ( a > 1e-4f && b > 1e-6f ) ratios.Add( a / b );
				}
				if ( ratios.Count > 0 ) { ratios.Sort(); w( $"  model lighting check: static props' own lighting is x{ratios[ratios.Count / 2]:0.###} of leaf ambient + {direct?.LightCount ?? 0} lights ({ratios.Count} props)" ); }
			}
			bool NearStatic( Vector3 at, Vector3[] cube )
			{
				var area = world.AreaAt( at );
				var near = staticLit.Where( q => q.Area == area ).Select( q => (q, d: Vector3.DistanceSquared( q.Center, at )) ).Where( x => x.d < 768f * 768f ).OrderBy( x => x.d ).Take( 8 ).ToList();
				if ( near.Count == 0 ) return false;
				Array.Clear( cube );
				var tw = 0f;
				foreach ( var (q, d) in near ) { var wgt = 1f / (d + 64f); tw += wgt; for ( var f = 0; f < 6; f++ ) cube[f] += q.Cube[f] * wgt; }
				for ( var f = 0; f < 6; f++ ) cube[f] /= tw;
				return true;
			}
			if ( leafAmb is not null || staticLit.Count > 0 )
			{
				// props the engine lights: one volume each with the light at the model's lighting origin. What moves (doors that
				// swing, slide or play an animation, physics props, riders) takes the probes where it is instead, so its light
				// follows it and each side of a door gets its own room's
				int still = 0, moving = 0;
				var bigProps = new List<BigProp>();
				foreach ( var (o, r, m, sc, lightAt, vmdl, movesAbout) in dynProps )
				{
					// drawn with its own light already
					if ( gmod is not null && !movesAbout ) continue;
					if ( models.Bounds( m ) is not { } b ) continue;
					var shape = vmdl is null ? null : models.Shape( vmdl );
					if ( movesAbout && leafAmb is not null )
					{
						moving++;
						var bmin = new Vector3( float.MaxValue ); var bmax = new Vector3( float.MinValue );
						var (lo, hi) = shape is null ? (b.Mins, b.Maxs) : (shape.Mins, shape.Maxs);
						for ( var k = 0; k < 8; k++ )
						{
							var wc = o + Vector3.Transform( new Vector3( (k & 1) != 0 ? hi.X : lo.X, (k & 2) != 0 ? hi.Y : lo.Y, (k & 4) != 0 ? hi.Z : lo.Z ) * sc, r );
							bmin = Vector3.Min( bmin, wc ); bmax = Vector3.Max( bmax, wc );
						}
						moverCentres.Add( (bmin + bmax) / 2 );
						if ( !InSky( o ) && !(vmdl ?? "").EndsWith( "_phys.vmdl" ) ) thresholdBoxes.Add( (bmin, bmax, "prop") ); // a door, not something that gets carried about
						continue;
					}
					var cube = new Vector3[6];
					var illum = lightAt ?? o + Vector3.Transform( b.Illum * sc, r );
					if ( leafAmb is not null ? !leafAmb.Sample( illum, cube, 0 ) : direct is null && !NearStatic( illum, cube ) ) continue;
					var leafOnly = (Vector3[])cube.Clone();
					direct?.AddModelDirect( illum, shape is null ? [] : shape.Vertices.Select( v => (o + Vector3.Transform( v.P * sc, r ), Vector3.Transform( v.N, r )) ).ToList(), cube );
					if ( lightAt is not null && Environment.GetEnvironmentVariable( "MP_LIGHTORIGIN" ) is not null )
						w( $"    lightingorigin {m} at {o}: " + string.Join( " ", cube.Select( v => $"{v.X:0.###},{v.Y:0.###},{v.Z:0.###}" ) ) );
					var centre = o + Vector3.Transform( (shape?.Center ?? (b.Mins + b.Maxs) / 2) * sc, r );
					still++;
					if ( shape is not null && direct is not null && leafAmb is not null )
					{
						var pmin = new Vector3( float.MaxValue ); var pmax = new Vector3( float.MinValue );
						for ( var k = 0; k < 8; k++ )
						{
							var wc = o + Vector3.Transform( new Vector3( (k & 1) != 0 ? shape.Maxs.X : shape.Mins.X, (k & 2) != 0 ? shape.Maxs.Y : shape.Mins.Y, (k & 4) != 0 ? shape.Maxs.Z : shape.Mins.Z ) * sc, r );
							pmin = Vector3.Min( pmin, wc ); pmax = Vector3.Max( pmax, wc );
						}
						if ( MathF.Max( pmax.X - pmin.X, MathF.Max( pmax.Y - pmin.Y, pmax.Z - pmin.Z ) ) >= BigProp.Least )
						{
							bigProps.Add( new BigProp( [(centre, cube)], pmin - new Vector3( 1 ), pmax + new Vector3( 1 ), illum, leafOnly ) );
							continue;
						}
					}
					propVols.Add( ("dynamic_prop_light", centre, cube) );
				}
				if ( bigProps.Count > 0 ) propGrids = BigPropGrids( bigProps, direct!, leafAmb!, AmbientProbes.StandingSpots( world, playMin, playMax ).Concat( moverCentres ).ToList(), propVols, w );

				w( $"  GMod model lighting for {still} props (leaf ambient + {direct?.LightCount ?? 0} compiled lights), {moving} moving ones lit where they are" + (leafAmb is null && direct is null ? " (from nearby static props: the map has no leaf ambient for its lightmaps)" : "") );
			}
			for ( var vi = 0; vi < propVols.Count; vi++ )
			{
				var (vname, vc, cube) = propVols[vi];
				var vmin = new Vector3( -0.5f ); var vmax = new Vector3( 0.5f );
				// something that moves has its centre in the same spot (a door dead centre in its frame): keep the volume off it
				foreach ( var mc in moverCentres )
				{
					var d = mc - vc;
					if ( MathF.Abs( d.X ) > 0.6f || MathF.Abs( d.Y ) > 0.6f || MathF.Abs( d.Z ) > 0.6f ) continue;
					var ax = MathF.Abs( d.X ) >= MathF.Abs( d.Y ) && MathF.Abs( d.X ) >= MathF.Abs( d.Z ) ? 0 : MathF.Abs( d.Y ) >= MathF.Abs( d.Z ) ? 1 : 2;
					if ( MathF.Abs( d[ax] ) < 0.02f ) { sameCentre++; continue; }
					if ( d[ax] > 0 ) vmax[ax] = MathF.Min( vmax[ax], d[ax] / 2 ); else vmin[ax] = MathF.Max( vmin[ax], d[ax] / 2 );
				}
				var vGo = GameObject( $"{vname}_{vi}", vc, Quaternion.Identity );
				AddComponent( vGo, Component( "Sandbox.LightProbeVolume", ("Bounds", new JsonObject { ["Mins"] = V3( vmin ), ["Maxs"] = V3( vmax ) }), ("Priority", PropPriority) ) );
				AddComponent( vGo, Component( "MpPrtAmbientProbes", ("Cube", string.Join( ",", cube.SelectMany( c => new[] { c.X, c.Y, c.Z } ).Select( F ) )) ) );
				AddChild( probesGo, vGo );
			}
			if ( sameCentre > 0 ) w( $"  {sameCentre} moving objects share a prop's exact centre and take its light" );
			if ( leafAmb is not null )
			{
				// GMod's own ambient light for models, from the BSP: no s&box bake needed
				var ambRel = $"maps/{bsp.Name}/{bsp.Name}_lightmap/ambient_half.txt";
				var ambPath = Path.Combine( projectRoot, "Assets", ambRel );
				Directory.CreateDirectory( Path.GetDirectoryName( ambPath )! );
				// what older versions wrote for this map
				try { File.Delete( Path.Combine( Path.GetDirectoryName( ambPath )!, "ambient.txt" ) ); }
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { } // in use: it does no harm
				// a fine probe volume around each room threshold: the opening plus a margin into the rooms on both sides
				var thr = new List<(Vector3, Vector3)>();
				foreach ( var (tmin, tmax, tcls) in thresholdBoxes )
				{
					var ext = tmax - tmin;
					if ( ext.X > 2048 || ext.Y > 2048 || ext.Z > 4096 || ext.X <= 0 ) continue;
					var c = (tmin + tmax) / 2;
					var half = Vector3.Max( ext / 2 + new Vector3( 48 ), new Vector3( 64 ) );
					thr.Add( (c - half, c + half) );
				}
				if ( gmLight is not null ) propGrids.AddRange( MoverGrids( bakedMovers, moverCentres, gmLight, world, w ) );
				var blocks = AmbientProbes.Write( leafAmb, direct, world, playMin, playMax, ambPath, w, thresholds: thr, props: propGrids, switches: switchLights );
				var ambStamp = blocks is null ? "" : Convert.ToHexString( System.IO.Hashing.XxHash64.Hash( File.ReadAllBytes( ambPath ) ) );
				var bi = 0;
				foreach ( var b in blocks ?? [] )
				{
					// each block lights what's inside it; higher priority than the bake volume around the whole map
					// placed at its middle: where two overlap, s&box takes the one whose own position is nearest
					var bc = (b.Mins + b.Maxs) / 2;
					var bGo = GameObject( $"ambient_{bi++}", bc, Quaternion.Identity );
					AddComponent( bGo, Component( "Sandbox.LightProbeVolume", ("Bounds", new JsonObject { ["Mins"] = V3( b.Mins - bc ), ["Maxs"] = V3( b.Maxs - bc ) }), ("Priority", b.Priority) ) );
					AddComponent( bGo, Component( "MpPrtAmbientProbes", ("DataPath", ambRel), ("Stamp", ambStamp), ("Cells", b.N), ("Offset", b.Offset), ("Switched", b.Switched) ) );
					AddChild( probesGo, bGo );
				}
			}
			roots.Add( (JsonNode)probesGo );
		}
		w( skyArea > 0 ? $"  3D skybox: {skyChildren} pieces in {bsp.Name}_skybox.scene, drawn behind the world at 1:{F( skyScale )} (s&box Skybox3D)" : "  no 3D skybox" );
		// ---- visibility: Source sends (and so draws) an entity only to players whose area connects to the entity's areas
		// through open areaportals. The BSP tree, leaf areas and areaportals go to a file; func_areaportal(window)
		// entities open and close the portals at run time, with their doors or by distance.
		{
			var visRel = $"maps/{bsp.Name}/{bsp.Name}_vis.txt";
			File.WriteAllText( Path.Combine( assets, visRel ), world.VisText( bsp, drawnParts ) );
			var portalCount = 0;
			foreach ( var e in ents )
			{
				string? KV( string k ) => e.TryGetValue( k, out var v ) && v.Count > 0 ? v[0] : null;
				var cls = KV( "classname" );
				if ( cls is not ("func_areaportal" or "func_areaportalwindow") ) continue;
				if ( !int.TryParse( KV( "portalnumber" ), out var key ) ) continue;
				var window = cls == "func_areaportalwindow";
				var pgo = GameObject( $"{cls} ({KV( "targetname" ) ?? key.ToString()})", Vector3.Zero, Quaternion.Identity );
				AddComponent( pgo, Component( "MpPrtAreaPortal", ("TargetName", KV( "targetname" ) ?? ""), ("PortalKey", key), ("Door", window ? "" : KV( "target" ) ?? ""),
					("StartOpen", window || KV( "StartOpen" ) != "0"),
					("FadeDist", window && float.TryParse( KV( "FadeDist" ), Inv, out var fd ) ? fd : 0f),
					("Window", window ? KV( "target" ) ?? "" : "") ) );
				AddChild( entGo, pgo );
				portalCount++;
			}
			var visGo = GameObject( "Map Visibility", Vector3.Zero, Quaternion.Identity );
			AddComponent( visGo, Component( "MpPrtVisibility", ("DataPath", visRel) ) );
			roots.Add( (JsonNode)visGo );
			w( $"  visibility: {portalCount} areaportals, entities drawn only where their area connects, {drawnParts.Count} parts of the world only where the map's visibility reaches (Source's rules)" );
		}
		roots.Add( (JsonNode)entGo );
		// NPC nodes: s&box walks NPCs over a navigation mesh made from the map's collision, so a map meant for NPCs gets one
		var npcNodes = ents.Count( x => x.TryGetValue( "classname", out var nc ) && nc.Count > 0 && nc[0].StartsWith( "info_node", StringComparison.OrdinalIgnoreCase ) );
		var navBake = $"maps/{bsp.Name}/{bsp.Name}_scene_data/navmesh/baked.navdata";
		if ( npcNodes > 0 )
		{
			var navGo = GameObject( "Navigation", Vector3.Zero, Quaternion.Identity );
			AddComponent( navGo, Component( "MpPrtNavigation" ) );
			foreach ( var (foot, ladderTop) in ladderWays )
			{
				var link = GameObject( "ladder", Vector3.Zero, Quaternion.Identity );
				AddComponent( link, Component( "Sandbox.NavMeshLink", ("LocalStartPosition", $"{F( foot.X )},{F( foot.Y )},{F( foot.Z )}"), ("LocalEndPosition", $"{F( ladderTop.X )},{F( ladderTop.Y )},{F( ladderTop.Z )}"),
					("IsBiDirectional", true), ("ConnectionRadius", 64), ("Type", "navigation/ladder.navlink") ) );
				AddChild( navGo, link );
			}
			roots.Add( (JsonNode)navGo );
			// an empty file: the editor makes the mesh when the map is opened and saves it here
			var navPath = Path.Combine( projectRoot, "Assets", navBake );
			Directory.CreateDirectory( Path.GetDirectoryName( navPath )! );
			File.WriteAllBytes( navPath, [] );
			w( $"  NPC path-finding: on ({npcNodes} NPC nodes in the map, {ladderWays.Count} ladders); s&box makes its navigation mesh when you open the map" );
		}
		foreach ( var extra in new[] { ropesGo, effectsGo, coverGo } ) if ( ((JsonArray)extra["Children"]!).Count > 0 ) roots.Add( (JsonNode)extra );
		if ( lightmapMeshes is { Count: > 0 } )
		{
			// tells MapPorter where s&box put each mesh in the lightmap, once the map is opened in the editor
			var lmProbe = GameObject( "MapPorter Lightmap Layout", Vector3.Zero, Quaternion.Identity );
			AddComponent( lmProbe, Component( "MpPrtLightmapProbe", ("MapName", bsp.Name) ) );
			roots.Add( (JsonNode)lmProbe );
		}

		// ---- sky
		var skyGo = GameObject( "2D Skybox", Vector3.Zero, Quaternion.Identity, "skybox" );
		var skyMat = skyName is null ? null : skyName.Equals( "painted", StringComparison.OrdinalIgnoreCase ) && paintedSky is { } ps1 ? mats.PaintedSky( ps1.Name, ParseVec( ps1.Top ), ParseVec( ps1.Bottom ) ) : mats.Sky( skyName );
		AddComponent( skyGo, Component( "Sandbox.SkyBox2D", ("SkyMaterial", skyMat ?? "materials/skybox/skybox_day_01.vmat"), ("SkyIndirectLighting", lightmapMeshes is null), ("Tint", "1,1,1,1") ) );
		roots.Insert( 0, (JsonNode)skyGo );
		JsonObject? skyScene = null;
		if ( skyRoots is not null )
		{
			// with a 3D skybox s&box draws the 2D sky of the skybox's scene, behind it (as Source draws the 2D sky behind the 3D one)
			var skyGo2 = GameObject( "2D Skybox", Vector3.Zero, Quaternion.Identity, "skybox" );
			AddComponent( skyGo2, Component( "Sandbox.SkyBox2D", ("SkyMaterial", skyMat ?? "materials/skybox/skybox_day_01.vmat"), ("SkyIndirectLighting", lightmapMeshes is null), ("Tint", "1,1,1,1") ) );
			skyRoots.Insert( 0, (JsonNode)skyGo2 );
			// s&box draws that sky after the skybox's see-through pieces, and over them: a dome of it goes behind them
			if ( skyMat is not null && SkyDome.Write( assets, skyMat ) is { } domeVmdl )
			{
				var dome = GameObject( "2D Skybox Dome", camOrigin, Quaternion.Identity );
				dome["Scale"] = SkyDome.ObjectScale;
				AddComponent( dome, Component( "Sandbox.ModelRenderer", ("Model", domeVmdl), ("RenderType", "Off"), ("Tint", "1,1,1,1") ) );
				skyRoots.Insert( 1, (JsonNode)dome );
			}
			skyScene = new JsonObject
			{
				["__guid"] = Guid.NewGuid().ToString(),
				["GameObjects"] = skyRoots,
				["SceneProperties"] = new JsonObject { ["NetworkInterpolation"] = true, ["TimeScale"] = 1, ["WantsSystemScene"] = false, ["Metadata"] = new JsonObject { ["Title"] = bsp.Name + " skybox" } },
				["ResourceVersion"] = 3,
				["Title"] = bsp.Name + " skybox",
				["Description"] = null,
				["__references"] = new JsonArray(),
				["__version"] = 3,
			};
		}

		roots.Add( (JsonNode)Display( gmLight?.Hdr ?? false, ents, colorCorrections > 0, sprites + beams > 0, gmod?.HasMirrors ?? false ) );
		w( $"  display: {(gmLight?.Hdr ?? false ? "Source's HDR auto exposure" : "LDR, no tonemapping or exposure")}, as in GMod" + (colorCorrections > 0 ? $"; {colorCorrections} color_correction" : "") );

		var info = GameObject( "Scene Information", Vector3.Zero, Quaternion.Identity );
		AddComponent( info, Component( "Sandbox.SceneInformation", ("Title", bsp.Name), ("Description", $"Converted from Garry's Mod by MapPorter ({DateTime.Now:yyyy-MM-dd})") ) );
		roots.Insert( 0, (JsonNode)info );

		var scene = new JsonObject
		{
			["__guid"] = Guid.NewGuid().ToString(),
			["GameObjects"] = roots,
			["SceneProperties"] = new JsonObject
			{
				["NetworkInterpolation"] = true,
				["TimeScale"] = 1,
				["WantsSystemScene"] = true,
				["Metadata"] = new JsonObject { ["Title"] = bsp.Name },
				// Source's human NPC: its hull, step, steepest floor and how far it jumps and drops
				["NavMesh"] = new JsonObject { ["Enabled"] = npcNodes > 0, ["IncludeStaticBodies"] = true, ["IncludeKeyframedBodies"] = true, ["EditorAutoUpdate"] = false, ["AgentHeight"] = 72, ["AgentRadius"] = 16, ["AgentStepSize"] = 18, ["AgentMaxSlope"] = 45,
					["GenerateLinks"] = npcNodes > 0, ["AgentMaxDrop"] = 192, ["AgentMaxJumpDistance"] = 250, ["AgentMaxJumpHeight"] = 80, ["ExcludedBodies"] = "nonav", ["IncludedBodies"] = "",
					["BakedDataPath"] = npcNodes > 0 ? new JsonObject { ["$reference_type"] = "filereference", ["path"] = navBake } : null },
				// GMod's lighting is baked (vrad): s&box's lightmap bake is the equivalent. Press Bake in the scene's Lightmap settings once per conversion.
				["Lightmap"] = new JsonObject { ["Size"] = "Size4096", ["Quality"] = "Medium", ["Denoise"] = true, ["RealtimeSunShadows"] = true, ["Bounces"] = 2, ["AmbientOcclusion"] = 128, ["BakeFog"] = false, ["ProbeSpacing"] = ProbeSpacing( probeSize ) },
			},
			["ResourceVersion"] = 3,
			["Title"] = bsp.Name,
			["Description"] = null,
			["__references"] = new JsonArray(),
			["__version"] = 3,
		};
		if ( lightmapMeshes is { Count: > 0 } && gmLight is not null )
		{
			var lmSettings = (JsonObject)scene["SceneProperties"]!["Lightmap"]!;
			var uvs = opt.LightmapUvs;
			if ( uvs is null && opt.SboxDir is not null && Directory.Exists( Path.Combine( opt.SboxDir, "data" ) ) )
				uvs = Directory.EnumerateFiles( Path.Combine( opt.SboxDir, "data" ), $"mapporter_lm_{bsp.Name}.txt", SearchOption.AllDirectories )
					.OrderByDescending( File.GetLastWriteTimeUtc ).FirstOrDefault();
			if ( uvs is not null ) w( $"  lightmap layout file: {uvs}" );
			// the 3D skybox is a scene of its own, and so has a lightmap of its own: sharing one would take the space from the map
			var skyMeshes = skyScene is null ? [] : lightmapMeshes.Where( m => ReferenceEquals( m.Component.Root, skyScene ) ).ToList();
			var skySet = skyMeshes.Select( m => m.Component ).ToHashSet( ReferenceEqualityComparer.Instance );
			LightmapWriter.Write( gmLight, lightmapMeshes.Where( m => !skySet.Contains( m.Component ) ).ToList(), lmSettings, projectRoot, bsp.Name, w, uvs );
			if ( skyMeshes.Count > 0 )
			{
				var skyName3d = bsp.Name + "_skybox";
				var skySettings = (JsonObject)lmSettings.DeepClone();
				skySettings.Remove( "Textures" );
				string? skyUvs = null;
				if ( opt.SboxDir is not null && Directory.Exists( Path.Combine( opt.SboxDir, "data" ) ) )
					skyUvs = Directory.EnumerateFiles( Path.Combine( opt.SboxDir, "data" ), $"mapporter_lm_{skyName3d}.txt", SearchOption.AllDirectories )
						.OrderByDescending( File.GetLastWriteTimeUtc ).FirstOrDefault();
				w( "  3D skybox's own lightmap:" );
				LightmapWriter.Write( gmLight, skyMeshes, skySettings, projectRoot, skyName3d, w, skyUvs, 2048, bsp.Name );
				skyScene!["SceneProperties"]!["Lightmap"] = skySettings;
				var skyProbe = GameObject( "MapPorter Lightmap Layout", Vector3.Zero, Quaternion.Identity );
				AddComponent( skyProbe, Component( "MpPrtLightmapProbe", ("MapName", skyName3d) ) );
				((JsonArray)skyScene["GameObjects"]!).Add( (JsonNode)skyProbe );
			}
		}
		// after the lightmaps: the copies share their meshes' place in it
		foreach ( var f in fading ) AddBlendCopies( f.Go, mats );
		gmod?.Finish( leafAmb, direct, w );
		if ( skyScene is not null )
		{
			// the spots of the skybox a player's view goes through: the playable map, scaled down
			if ( gmod is null && playMin.X <= playMax.X ) SkyFar.Apply( (JsonArray)skyScene["GameObjects"]!, assets, mats, models, (camOrigin + playMin / skyScale, camOrigin + playMax / skyScale), w );
			var skyScenePath = Path.Combine( assets, "maps", bsp.Name, bsp.Name + "_skybox.scene" );
			Directory.CreateDirectory( Path.GetDirectoryName( skyScenePath )! );
			File.WriteAllText( skyScenePath, skyScene.ToJsonString( new JsonSerializerOptions { WriteIndented = false, TypeInfoResolver = CacheJson.Default } ) );
		}
		lightmapMeshes = null;
		gmod = null;
		var scenePath = Path.Combine( assets, "maps", bsp.Name, bsp.Name + ".scene" );
		Directory.CreateDirectory( Path.GetDirectoryName( scenePath )! );
		File.WriteAllText( scenePath, scene.ToJsonString( new JsonSerializerOptions { WriteIndented = false, TypeInfoResolver = CacheJson.Default } ) );

		RetireOldScripts( assets, w );

		w( "" );
		w( $"Baked {bsp.Name} -> {scenePath}" );
		w( $"  {lightCount} lights" );
		w( $"  {brushCount} world brushes, {world.DispInfos.Length} displacements, {mats.MaterialsWritten} materials, {mats.TexturesWritten} textures written" );
		w( $"  {overlayCount} overlays" );
		w( $"  {staticProps} static props, {propCount} entity props, {models.ModelsWritten} models written" + (staticMissing > 0 ? $" ({staticMissing} static props skipped)" : "") );
		w( $"  {sounds.SoundsWritten} sounds written, {soundscapes} soundscape areas ({sounds.ScapesWritten} soundscapes written)" );
		w( $"  {sprites} glow sprites, {beams} light beams" );
		foreach ( var p in sounds.Problems.Distinct().Take( 20 ) ) w( "    sound: " + p );
		if ( models.Problems.Count > 0 )
		{
			w( $"  {models.Problems.Distinct().Count()} model problems:" );
			foreach ( var p in models.Problems.Distinct().Take( 40 ) ) w( "    " + p );
		}
		if ( ropes.Count > 0 ) w( $"  {ropes.Count} ropes" );
		if ( particleCount > 0 ) w( $"  {particleCount} particle effects" );
		foreach ( var note in effectNotes ) w( "    " + note );
		if ( luaInputs > 0 ) w( $"  {luaInputs} outputs that ran Lua now send its inputs directly (without its conditions, such as admin only)" );
		if ( handled > 0 ) w( $"  {handled} entities already covered by the rest of the conversion, or with nothing to do in s&box" );
		if ( skipped.Count > 0 )
		{
			w( "  Entities not converted yet:" );
			foreach ( var (k, v) in skipped ) w( $"    {v,4}  {k}" );
		}
		if ( mats.Problems.Count > 0 )
		{
			w( $"  {mats.Problems.Count} material problems:" );
			foreach ( var p in mats.Problems.Distinct().Take( 60 ) ) w( "    " + p );
		}
	}

	static bool SamePlane( BspWorld.Plane a, BspWorld.Plane b ) => Vector3.Dot( a.Normal, b.Normal ) > 0.999f && MathF.Abs( a.Dist - b.Dist ) < 0.5f;

	/// <summary>The sides of a trigger's brushes, relative to the middle of its bounds, or "" when it is one plain box.</summary>
	static string TriggerShape( BspWorld w, int model )
	{
		var brushes = w.ModelBrushes( model ).ToList();
		var middle = (w.Models[model].Mins + w.Models[model].Maxs) / 2;
		var plain = true;
		var shapes = new List<string>();
		foreach ( var bi in brushes )
		{
			var b = w.Brushes[bi];
			var sides = new List<string>();
			for ( var s = b.FirstSide; s < b.FirstSide + b.NumSides; s++ )
			{
				var plane = w.Planes[w.BrushSides[s].Plane];
				var n = plane.Normal;
				if ( MathF.Max( MathF.Abs( n.X ), MathF.Max( MathF.Abs( n.Y ), MathF.Abs( n.Z ) ) ) < 0.9999f ) plain = false;
				sides.Add( $"{F( n.X )} {F( n.Y )} {F( n.Z )} {F( plane.Dist - Vector3.Dot( n, middle ) )}" );
			}
			shapes.Add( string.Join( ",", sides ) );
		}
		return plain && brushes.Count <= 1 ? "" : string.Join( ";", shapes );
	}

	static bool IsCentered( BspWorld w, int model )
	{
		var m = w.Models[model];
		var c = (m.Mins + m.Maxs) / 2;
		return c.Length() < Math.Max( 64, (m.Maxs - m.Mins).Length() );
	}

	/// <summary>An entity's "rendercolor" (and "renderamt" when its render mode blends) as an s&box colour, or null when white.</summary>
	static string? RenderColor( Func<string, string?> K )
	{
		var rc = K( "rendercolor" );
		if ( rc is null ) return null;
		var p = rc.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		if ( p.Length < 3 || !float.TryParse( p[0], Inv, out var r ) || !float.TryParse( p[1], Inv, out var g ) || !float.TryParse( p[2], Inv, out var b ) ) return null;
		var a = 255f;
		if ( K( "rendermode" ) is { } rm && rm != "0" && float.TryParse( K( "renderamt" ), Inv, out var ra ) ) a = ra;
		if ( r >= 255 && g >= 255 && b >= 255 && a >= 255 ) return null;
		return $"{F( r / 255 )},{F( g / 255 )},{F( b / 255 )},{F( a / 255 )}";
	}

	/// <summary>What is see-through right in front of a window's stand-in, such as the force field across a hangar door, must be
	/// drawn after it while the stand-in fades. s&box draws see-through things from far to near by the nearest point of their
	/// boxes, and a room's box often reaches past the door's. So the door gets a copy whose box goes around both, with a speck at
	/// either corner, and MpPrtInFront draws that one during the fade. Only for what GMod gives no light: the copy has no place
	/// in the lightmap, so a tiny black volume keeps it as unlit as the original.</summary>
	static void KeepInFront( List<(JsonObject Go, Vector3 Mins, Vector3 Maxs, string Name)> fading, List<(JsonObject Go, Vector3 Mins, Vector3 Maxs, List<Poly> Faces)> glassy,
		MaterialConverter mats, GmodLighting? light, List<(string Name, Vector3 Centre, Vector3[] Cube)> volumes )
	{
		const float Near = 64, Past = 16, Speck = 0.5f;
		foreach ( var (go, mins, maxs, faces) in glassy )
		{
			var behind = fading.Where( f =>
			{
				Vector3 lo = Vector3.Max( mins, f.Mins - new Vector3( Near ) ), hi = Vector3.Min( maxs, f.Maxs + new Vector3( Near ) );
				return lo.X <= hi.X && lo.Y <= hi.Y && lo.Z <= hi.Z;
			} ).ToList();
			if ( behind.Count == 0 || faces.Count == 0 || !faces.All( p => mats.IsSeeThrough( mats.Get( p.Material ) ) && light?.Has( p.LightFace ) != true ) ) continue;
			Vector3 from = behind.Aggregate( mins, ( v, f ) => Vector3.Min( v, f.Mins ) ) - new Vector3( Past ), to = behind.Aggregate( maxs, ( v, f ) => Vector3.Max( v, f.Maxs ) ) + new Vector3( Past );
			var at = ParseVec( ((string)go["Position"]!).Replace( ',', ' ' ) );
			var around = new List<Poly>( faces );
			foreach ( var (corner, way) in new[] { (from - at, 1f), (to - at, -1f) } )
				around.Add( new Poly
				{
					Points = [corner, corner + new Vector3( Speck * way, 0, 0 ), corner + new Vector3( 0, Speck * way, 0 )], Material = faces[0].Material,
					UAxis = faces[0].UAxis, VAxis = faces[0].VAxis, Scale = faces[0].Scale, Offset = faces[0].Offset, TexWidth = faces[0].TexWidth, TexHeight = faces[0].TexHeight,
				} );
			if ( (gmod is not null ? GmodFaces( "in_front", around, Vector3.Zero ) : BrushObject( "in_front", around, mats, false, relativeTo: Vector3.Zero, isStatic: false, separate: true, noCollision: true )) is not { } copy ) continue;
			var original = ((JsonArray)go["Children"]!).OfType<JsonObject>().First( k => (string?)k["Name"] == "faces" );
			var (kind, colour) = gmod is not null ? ("Sandbox.ModelRenderer", "Tint") : ("Sandbox.MeshComponent", "Color");
			var part = ((JsonArray)copy["Components"]!).OfType<JsonObject>().First( c => (string?)c["__type"] == kind );
			part["RenderType"] = "ShadowsOnly";
			part[colour] = ((JsonArray)original["Components"]!).OfType<JsonObject>().First( c => (string?)c["__type"] == kind )[colour]!.DeepClone();
			AddChild( go, copy );
			AddComponent( go, Component( "MpPrtInFront", ("StandIns", string.Join( ";", behind.Select( f => f.Name ) )) ) );
			if ( gmod is null && !volumes.Any( v => v.Centre == (from + to) / 2 ) ) volumes.Add( ("unlit", (from + to) / 2, new Vector3[6]) );
		}
	}

	/// <summary>Gives every drawn mesh of a fading brush a copy in see-through materials, which MpPrtFadeBrush shows while the
	/// brush is part faded. Solid materials can't blend, and see-through ones sort badly when the brush is fully solid.</summary>
	static void AddBlendCopies( JsonObject go, MaterialConverter mats )
	{
		foreach ( var k in ((JsonArray)go["Children"]!).OfType<JsonObject>().ToList() )
			foreach ( var c in ((JsonArray)k["Components"]!).OfType<JsonObject>().ToList() )
			{
				if ( gmod is not null && c["__type"]?.GetValue<string>() == "MpPrtGmod" )
				{
					var twin = NewGuids( k.DeepClone() );
					twin["Name"] = "fade_blend";
					foreach ( var tc in ((JsonArray)twin["Components"]!).OfType<JsonObject>() )
						if ( tc["__type"]!.GetValue<string>() == "MpPrtGmod" ) gmod.Copied( tc, gmod.BlendedCopy( c["Mesh"]!.GetValue<int>() ) );
						else tc["RenderType"] = "ShadowsOnly";
					AddChild( go, (JsonObject)twin );
					continue;
				}
				if ( c["__type"]?.GetValue<string>() != "Sandbox.MeshComponent" || c["RenderType"]?.GetValue<string>() == "Off" || c["HideInGame"]?.GetValue<bool>() == true ) continue;
				var copy = (JsonObject)c.DeepClone();
				copy["__guid"] = Guid.NewGuid().ToString();
				copy["Collision"] = "None";
				copy["RenderType"] = "ShadowsOnly";
				var used = (JsonArray)copy["Mesh"]!["Materials"]!;
				for ( var i = 0; i < used.Count; i++ ) if ( used[i]?.GetValue<string>() is { } m ) used[i] = mats.Blended( m );
				var child = (JsonObject)k.DeepClone();
				child["__guid"] = Guid.NewGuid().ToString();
				child["Name"] = "fade_blend";
				child["Children"] = new JsonArray();
				child["Components"] = new JsonArray( copy );
				AddChild( go, child );
			}
	}

	// a prop's own light goes before the light of the room, which has priorities up to 9; big props' grids are in between
	const int PropPriority = 10000, MoverPriority = PropPriority - 1;

	/// <summary>Big props that share a box and a light: where the middle of each is drawn with its light as one ambient cube,
	/// their box, and the lighting origin and leaf ambient of the first.</summary>
	sealed record BigProp( List<(Vector3 Centre, Vector3[] Cube)> Props, Vector3 Mins, Vector3 Maxs, Vector3 Origin, Vector3[] Leaf )
	{
		/// <summary>From this size on a prop's light differs enough from one end to the other.</summary>
		public const float Least = 192;
		public float Size => (Maxs.X - Mins.X) * (Maxs.Y - Mins.Y) * (Maxs.Z - Mins.Z);
		public bool Holds( BigProp other ) => other.Props.Any( p => Vector3.Clamp( p.Centre, Mins, Maxs ) == p.Centre );
	}

	/// <summary>The engine lights each vertex of a model by the lamps from where that vertex is, but s&box lights a whole model
	/// by one ambient cube unless it is in a probe grid. So a big prop gets a grid over its box. s&box gives an object the volume
	/// with the highest priority around the object's middle, so props in the middle of each other share a grid if their light is
	/// alike, and a grid that would light the players in it wrong isn't used: those props keep one cube each.</summary>
	static List<AmbientProbes.PropGrid> BigPropGrids( List<BigProp> props, ModelLighting direct, LeafAmbient leaf, List<Vector3> others,
		List<(string Name, Vector3 Centre, Vector3[] Cube)> single, Action<string> log )
	{
		const float Alike = 0.03f, Wrong = 0.05f, Same = 0.02f;
		var count = props.Count;
		for ( var i = 0; i < props.Count; i++ )
			for ( var j = props.Count - 1; j > i; j-- )
			{
				BigProp a = props[i], b = props[j];
				if ( !a.Holds( b ) || !b.Holds( a ) ) continue;
				Vector3 lo = Vector3.Min( a.Mins, b.Mins ), hi = Vector3.Max( a.Maxs, b.Maxs );
				if ( AmbientProbes.Difference( direct.ModelGrid( a.Origin, a.Leaf, lo, hi, 4 ), direct.ModelGrid( b.Origin, b.Leaf, lo, hi, 4 ) ) > Alike ) continue;
				props[i] = a with { Props = [.. a.Props, .. b.Props], Mins = lo, Maxs = hi };
				props.RemoveAt( j );
				j = props.Count; // its box has grown: look at the others again
			}
		var grids = new List<AmbientProbes.PropGrid>();
		var used = new List<BigProp>();
		foreach ( var p in props.OrderBy( p => p.Size ) )
		{
			var size = p.Maxs - p.Mins;
			var n = (int)Math.Clamp( MathF.Ceiling( MathF.Max( size.X, MathF.Max( size.Y, size.Z ) ) / 96 ), 4, 12 );
			// a smaller prop's grid goes first where both are
			if ( used.Count < PropPriority - 100 && !used.Any( u => u.Holds( p ) ) )
			{
				var grid = direct.ModelGrid( p.Origin, p.Leaf, p.Mins, p.Maxs, n );
				// not worth it where one cube looks the same
				var plain = Enumerable.Range( 0, grid.Length ).Select( i => p.Props[0].Cube[i % 6] ).ToArray();
				if ( AmbientProbes.Difference( grid, plain ) > Same && AmbientProbes.Difference( grid, n, p.Mins, p.Maxs, others, leaf, direct ) <= Wrong )
				{
					used.Add( p );
					grids.Add( new AmbientProbes.PropGrid( p.Mins, p.Maxs, n, grid, MoverPriority - used.Count ) );
					continue;
				}
			}
			foreach ( var (centre, cube) in p.Props ) single.Add( ("dynamic_prop_light", centre, cube) );
		}
		log( $"  {used.Sum( u => u.Props.Count )} of {count} big props lit by {grids.Count} probe grids of their own ({grids.Sum( g => g.N * g.N * g.N ):n0} probes)" );
		return grids;
	}

	/// <summary>A sliding brush entity: its place in the map, how far it goes from there, and its faces relative to that place.</summary>
	sealed record BakedMover( Vector3 Origin, Vector3 From, Vector3 To, List<Poly> Faces );

	/// <summary>In GMod a brush that moves keeps the lightmap vrad gave it where it stood in the map. s&box can't draw a
	/// lightmap on something that moves, so each side's lightmap goes into a probe grid for that one object: a probe's six
	/// directions hold the light of the faces looking that way, nearest the probe.
	/// <para>s&box gives an object the volume around its middle. The grid is a sheet through the middle, only a tenth of a unit
	/// thick and as long as the way it moves, so it stays with the door and people walking through the doorway don't get the
	/// door's light. Reading beside the sheet gives the light at its edge, and nothing is lost by it: the two big sides of a
	/// door are different directions of the same probes.</para></summary>
	static List<AmbientProbes.PropGrid> MoverGrids( List<BakedMover> movers, List<Vector3> centres, GmodLighting gm, BspWorld world, Action<string> log )
	{
		const float Thin = 0.05f, Luxel = 16, Step = 32;
		const int Most = 24;
		var grids = new List<AmbientProbes.PropGrid>();
		var shared = 0;
		double off = 0, total = 0;
		foreach ( var m in movers )
		{
			// the lightmap as points of light
			var lit = new List<(Vector3 P, Vector3 N, Vector3 Light, float Area)>();
			Vector3 mins = new( float.MaxValue ), maxs = new( float.MinValue );
			foreach ( var f in m.Faces )
			{
				foreach ( var p in f.Points ) { mins = Vector3.Min( mins, m.Origin + p ); maxs = Vector3.Max( maxs, m.Origin + p ); }
				if ( !gm.Has( f.LightFace ) ) continue;
				var n = world.Planes[world.Faces[f.LightFace].Plane].Normal;
				var baked = f.UvPoints ?? f.Points; // where the face is in the .bsp
				for ( var i = 1; i + 1 < f.Points.Count; i++ )
				{
					Vector3 a = f.Points[i] - f.Points[0], b = f.Points[i + 1] - f.Points[0], la = baked[i] - baked[0], lb = baked[i + 1] - baked[0];
					var parts = Math.Clamp( (int)MathF.Ceiling( MathF.Max( a.Length(), b.Length() ) / Luxel ), 1, 64 );
					var area = Vector3.Cross( a, b ).Length() / 2 / (parts * parts);
					for ( var x = 0; x < parts; x++ )
						for ( var y = 0; x + y < parts; y++ )
							for ( var half = 0; half < (x + y + 1 < parts ? 2 : 1); half++ )
							{
								float u = (x + (half + 1) / 3f) / parts, v = (y + (half + 1) / 3f) / parts;
								lit.Add( (m.Origin + f.Points[0] + a * u + b * v, n, gm.Sample( f.LightFace, baked[0] + la * u + lb * v ), area) );
							}
				}
			}
			if ( lit.Count == 0 ) continue;

			// the sheet: thin across the door, where it doesn't move
			var size = maxs - mins;
			var way = m.To - m.From;
			var thin = Enumerable.Range( 0, 3 ).Where( k => MathF.Abs( way[k] ) < 0.001f ).OrderBy( k => size[k] ).Cast<int?>().FirstOrDefault();
			if ( thin is not { } across ) continue;
			Vector3 lo = Vector3.Min( mins + Vector3.Min( m.From, m.To ), mins ), hi = Vector3.Max( maxs + Vector3.Max( m.From, m.To ), maxs );
			var middle = (mins + maxs) / 2;
			lo[across] = middle[across] - Thin; hi[across] = middle[across] + Thin;
			for ( var k = 0; k < 3; k++ ) if ( hi[k] - lo[k] < 2 * Thin ) { lo[k] = middle[k] - Thin; hi[k] = middle[k] + Thin; }
			// something else that moves is centred in the sheet: it would take this door's light
			if ( centres.Any( c => (c - middle).Length() > 0.01f && Vector3.Clamp( c, lo, hi ) == c ) || centres.Count( c => (c - middle).Length() <= 0.01f ) > 1 ) { shared++; continue; }

			var span = hi - lo;
			var cells = (int)Math.Clamp( MathF.Ceiling( MathF.Max( span.X, MathF.Max( span.Y, span.Z ) ) / Step ), 2, Most );
			var step = span / cells;
			// what goes further than its own length has the same light all along its way
			var along = Vector3.One;
			for ( var k = 0; k < 3; k++ ) if ( k == across || MathF.Abs( way[k] ) > 1.5f * size[k] ) along[k] = 0;
			var cube = new Vector3[cells * cells * cells * 6];
			var one = new Vector3[6];
			for ( var c = 0; c < cells * cells * cells; c++ )
			{
				Span<int> at = [c % cells, c / cells % cells, c / (cells * cells)];
				if ( at[across] > 0 )
				{
					// the same light all through the sheet
					at[across] = 0;
					Array.Copy( cube, ((at[2] * cells + at[1]) * cells + at[0]) * 6, cube, c * 6, 6 );
					continue;
				}
				var probe = Vector3.Clamp( lo + new Vector3( at[0] + 0.5f, at[1] + 0.5f, at[2] + 0.5f ) * step, mins, maxs );
				var all = Vector3.Zero; var allWeight = 0f;
				Span<float> weights = stackalloc float[6];
				Array.Clear( one );
				foreach ( var s in lit )
				{
					var d = (s.P - probe) * along / Vector3.Max( step, new Vector3( Luxel ) );
					var near = 1 / (1 + d.LengthSquared());
					near *= near; near *= near * s.Area;
					all += s.Light * near; allWeight += near;
					for ( var k = 0; k < 3; k++ )
					{
						var face = s.N[k] > 0 ? k : k + 3;
						one[face] += s.Light * (near * s.N[k] * s.N[k]); weights[face] += near * s.N[k] * s.N[k];
					}
				}
				// a side without faces is never seen
				for ( var f = 0; f < 6; f++ ) cube[c * 6 + f] = weights[f] > 1e-9f ? one[f] / weights[f] : all / allWeight;
			}
			grids.Add( new AmbientProbes.PropGrid( lo, hi, cells, cube, MoverPriority ) );
			foreach ( var s in lit )
			{
				off += s.Area * AmbientProbes.Difference( cube, cells, (s.P - lo) / span, s.N, s.Light );
				total += s.Area;
			}
		}
		if ( movers.Count > 0 ) log( $"  {grids.Count} doors and buttons keep their own lightmap ({grids.Sum( g => g.N * g.N * g.N ):n0} probes, average difference {255 * off / Math.Max( total, 1 ):0.0} of 255)" + (shared > 0 ? $", {shared} have something else moving through their middle and take the room's light" : "") );
		return grids;
	}

	static void TintMeshes( JsonObject go, string color )
	{
		if ( go["Components"] is JsonArray cs )
			foreach ( var c in cs.OfType<JsonObject>() )
				if ( c["__type"]?.GetValue<string>() == "Sandbox.MeshComponent" && c["RenderType"]?.GetValue<string>() != "Off" ) c["Color"] = color;
				else if ( c["__type"]?.GetValue<string>() == "Sandbox.ModelRenderer" ) c["Tint"] = color;
		if ( go["Children"] is JsonArray ks ) foreach ( var k in ks.OfType<JsonObject>() ) TintMeshes( k, color );
	}

	/// <summary>Source "angles"-style move direction (pitch yaw roll) as a vector.</summary>
	static Vector3 AngleForward( Vector3 a )
	{
		var p = a.X * MathF.PI / 180; var y = a.Y * MathF.PI / 180;
		return new Vector3( MathF.Cos( p ) * MathF.Cos( y ), MathF.Cos( p ) * MathF.Sin( y ), -MathF.Sin( p ) );
	}

	/// <summary>Outputs of one kind ("OnPressed") as "target,input,param,delay" lines.</summary>
	static string Outputs( Dictionary<string, List<string>> e, string key )
	{
		var list = e.FirstOrDefault( kv => string.Equals( kv.Key, key, StringComparison.OrdinalIgnoreCase ) ).Value;
		return list is null ? "" : string.Join( "\n", list.Select( v => v.Replace( '\u001b', ',' ) ) );
	}

	/// <summary>The MapPorter runtime component for a moving or pressable brush entity, or null.</summary>
	static JsonObject? EntityBehaviour( string cls, Dictionary<string, List<string>> e, BspWorld.Model model, SoundConverter sounds )
	{
		string? K( string key ) => e.TryGetValue( key, out var v ) && v.Count > 0 ? v[0] : null;
		float N( string key, float def ) => float.TryParse( K( key ), System.Globalization.NumberStyles.Float, Inv, out var f ) ? f : def;
		var flags = (int)N( "spawnflags", 0 );
		var target = K( "targetname" ) ?? "";
		var size = model.Maxs - model.Mins;
		switch ( cls )
		{
			case "func_door":
			case "func_movelinear":
			{
				var dir = AngleForward( ParseVec( K( "movedir" ) ) );
				float dist;
				if ( cls == "func_movelinear" ) dist = N( "movedistance", 100 );
				else dist = MathF.Abs( dir.X ) * size.X + MathF.Abs( dir.Y ) * size.Y + MathF.Abs( dir.Z ) * size.Z - N( "lip", 0 );
				var door = cls == "func_door";
				// a door with no name and no use flag opens when touched, as in Source
				var touch = door && ((flags & 1024) != 0 || ((flags & 256) == 0 && target.Length == 0));
				var ext = size / 2 + new Vector3( 48 );
				var openStart = sounds.Get( door ? K( "noise1" ) : K( "startsound" ) );
				var openStop = sounds.Get( door ? K( "noise2" ) : K( "stopsound" ) );
				return Component( "MpPrtMover",
					("TargetName", target),
					("MoveDirection", V3( dir )),
					("Distance", MathF.Max( 0, dist )),
					("Speed", N( "speed", 100 )),
					("Wait", door ? N( "wait", 4 ) : -1),
					("StartPosition", door ? (N( "spawnpos", 0 ) > 0 || (flags & 1) != 0 ? 1 : 0) : Math.Clamp( N( "startposition", 0 ), 0, 1 )),
					// the map holds a func_door closed, and a func_movelinear where it starts
					("PlacedClosed", door),
					("UseOpens", door && (flags & 256) != 0),
					("TouchOpens", touch),
					("Toggle", door && (flags & 32) != 0),
					("Locked", (flags & 2048) != 0),
					("TouchExtents", V3( ext )),
					("OnOpen", Outputs( e, "OnOpen" )),
					("OnClose", Outputs( e, "OnClose" )),
					("OnFullyOpen", Outputs( e, "OnFullyOpen" )),
					("OnFullyClosed", Outputs( e, "OnFullyClosed" )),
					("OpenStartSound", openStart),
					("OpenStopSound", openStop),
					("CloseStartSound", K( "startclosesound" ) is { Length: > 1 } scs ? sounds.Get( scs ) : openStart),
					("CloseStopSound", K( "closesound" ) is { Length: > 1 } cs ? sounds.Get( cs ) : openStop) );
			}
			case "func_door_rotating":
			{
				var dist = N( "distance", 90 );
				if ( (flags & 2) != 0 ) dist = -dist;
				return Component( "MpPrtDoorRotating",
					("TargetName", target),
					("Distance", dist),
					("StartOpen", N( "spawnpos", 0 ) > 0),
					("Speed", N( "speed", 100 )),
					("Wait", (flags & 32) != 0 ? -1 : N( "wait", 4 )),
					("Locked", (flags & 2048) != 0),
					("UseOpens", (flags & 256) != 0),
					// one-way doors always swing the same way; others swing away from whoever opens them
					("OpenDirection", (flags & 16) != 0 ? 1 : 0),
					("Axis", (flags & 64) != 0 ? 1 : (flags & 128) != 0 ? 2 : 0),
					("MoveSound", sounds.Get( K( "noise1" ) )),
					("CloseSound", sounds.Get( K( "noise2" ) )),
					("OnOpen", Outputs( e, "OnOpen" )),
					("OnClose", Outputs( e, "OnClose" )) );
			}
			case "func_tanktrain":
			case "func_tracktrain":
				// moves along its path_track chain; "startspeed" is its top speed, "speed" the speed it starts with
				return Component( "MpPrtTrain",
					("TargetName", target),
					("FirstPath", K( "target" ) ?? ""),
					("MaxSpeed", MathF.Abs( N( "startspeed", 100 ) )),
					("InitialSpeed", N( "speed", 0 )),
					("Height", N( "height", 0 )),
					("FixedOrientation", (flags & 16) != 0),
					("NoPitch", (flags & 1) != 0),
					("NoControl", (flags & 2) != 0),
					("OrientationType", (int)N( "orientationtype", 1 )),
					("VelocityType", (int)N( "velocitytype", 0 )),
					("Wheels", N( "wheels", 0 )),
					("Bank", N( "bank", 0 )),
					("OnTrainStart", Outputs( e, "OnStart" )),
					("OnNext", Outputs( e, "OnNext" )),
					("StartSound", sounds.Get( K( "StartSound" ) )),
					("MoveSound", sounds.Get( K( "MoveSound" ) )),
					("StopSound", sounds.Get( K( "StopSound" ) )) );
			case "func_button":
				return Component( "MpPrtButton",
					("TargetName", target),
					("OnPressed", Outputs( e, "OnPressed" )),
					("Wait", N( "wait", 1 )),
					("UseActivates", (flags & 1024) != 0 || (flags & 256) == 0),
					("Locked", (flags & 2048) != 0),
					("Toggle", (flags & 32) != 0),
					("OnIn", Outputs( e, "OnIn" )),
					("OnOut", Outputs( e, "OnOut" )),
					("OnUseLocked", Outputs( e, "OnUseLocked" )),
					("OnDamaged", Outputs( e, "OnDamaged" )),
					("DamageActivates", (flags & 512) != 0),
					("PressSound", int.TryParse( K( "sounds" ), out var bs ) && bs > 0 ? sounds.Get( $"Buttons.snd{bs}" ) : "") );
		}
		return null;
	}

	/// <summary>Puts the runtime components (doors, buttons...) into the project's Code folder.</summary>
	/// <summary>Light-probe spacing for the bake. s&box traces probes after the lightmap's surfaces in the same GPU batches,
	/// and a probe costs far more than a surface texel, so a dense grid makes one batch run past the 20 s GPU timeout on
	/// slower cards. Probes only light moving things (players, physics props), so the grid is kept to about 20k probes.</summary>
	const int StaticFlag = 0x8000;
	static void MarkStatic( JsonObject go )
	{
		go["Flags"] = (go["Flags"]?.GetValue<int>() ?? 0) | StaticFlag;
		if ( go["Children"] is JsonArray kids ) foreach ( var k in kids ) if ( k is JsonObject ko ) MarkStatic( ko );
	}

	static int ProbeSpacing( Vector3 size )
	{
		const double Budget = 20_000;
		var volume = Math.Max( 1.0, (double)size.X * size.Y * size.Z );
		var spacing = Math.Cbrt( volume / Budget );
		return Math.Max( 64, (int)Math.Ceiling( spacing / 32 ) * 32 );
	}

	static void WriteRuntimeCode( string projectRoot, Action<string> w )
	{
		foreach ( var name in new[] { "MpPrtEntities.csx", "MpPrtEffects.csx", "MpPrtNavigation.csx", "MpPrtGmod.csx", "mapporter_gmod.shader", "MpPrtLightmapProbe.csx", "MpPrtAmbientProbes.csx", "MpPrtColorCorrection.csx", "mapporter_color_correction.shader", "MpPrtGlow.csx", "mapporter_glow.shader", "MpPrtMirror.csx", "mapporter_mirror.shader" } )
		{
			using var res = typeof( Baker ).Assembly.GetManifestResourceStream( name );
			if ( res is null ) continue;
			using var reader = new StreamReader( res );
			var code = reader.ReadToEnd();
			var folder = name.EndsWith( ".shader" ) ? "shaders" : "scripts";
			var path = Path.Combine( projectRoot, "Assets", folder, "mapporter", name );
			if ( File.Exists( path ) && File.ReadAllText( path ) == code ) continue;
			Directory.CreateDirectory( Path.GetDirectoryName( path )! );
			File.WriteAllText( path, code );
			w( $"  wrote Assets/{folder}/mapporter/{name}" );
		}
	}

	/// <summary>Before v132 the runtime components were called MapEntity, MapButton and so on (GmdEntity in v131). A scene stores a component by its
	/// short name, so a gamemode with a class of the same name could take its place. The old scripts go once no scene uses them.</summary>
	static void RetireOldScripts( string assets, Action<string> w )
	{
		var folder = Path.Combine( assets, "scripts", "mapporter" );
		if ( !Directory.Exists( folder ) ) return;
		var old = Directory.GetFiles( folder ).Where( f => System.Text.RegularExpressions.Regex.IsMatch( Path.GetFileName( f ),
			@"^(Map|Gmd)(Entities|Effects|Navigation|LightmapProbe|AmbientProbes|ColorCorrection|Lighting)\.csx", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ).ToList();
		if ( old.Count == 0 ) return;
		var uses = new System.Text.RegularExpressions.Regex( "\"__type\":\\s*\"(Map|Gmd)[A-Z]" );
		var scenes = Directory.EnumerateFiles( assets, "*", SearchOption.AllDirectories )
			.Where( f => f.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) || f.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) )
			.Where( f => uses.IsMatch( File.ReadAllText( f ) ) ).Select( f => Path.GetRelativePath( assets, f ) ).ToList();
		if ( scenes.Count > 0 )
		{
			w( "  These scenes were made by an older MapPorter. They still work, but convert those maps again: their component names can clash with a gamemode's." );
			foreach ( var s in scenes ) w( "    " + s );
			return;
		}
		foreach ( var f in old )
		{
			try { File.Delete( f ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { w( $"  couldn't delete the old script {f}: {e.Message}" ); }
		}
		w( "  removed MapPorter's old scripts, which no scene uses any more" );
	}

	// the joints of a GMod player that shape a pose, in the order MpPrtPod reads them
	static readonly string[] poseJoints = [ "Pelvis", "Neck1", "Head1",
		"L_Clavicle", "L_UpperArm", "L_Forearm", "L_Hand", "L_Thigh", "L_Calf", "L_Foot", "L_Toe0",
		"R_Clavicle", "R_UpperArm", "R_Forearm", "R_Hand", "R_Thigh", "R_Calf", "R_Foot", "R_Toe0" ];

	/// <summary>A prisoner pod's seat: where its passenger goes, and the pose GMod gives them there (GM:HandlePlayerDriving:
	/// standing in the inner pod, sitting in any other), taken from GMod's own player animations.</summary>
	static JsonObject Pod( ScanResult scan, string model, Quaternion turn, Func<string, string?> K, Dictionary<string, List<string>> e )
	{
		var seat = Vector3.Zero; var facing = turn;
		if ( scan.Read( Paths.Norm( model ) ) is { } mdl && BonePose.Attachment( mdl, "vehicle_feet_passenger0" ) is { } feet ) { seat = feet.At; facing = turn * feet.Turn; }
		var ahead = Vector3.Transform( Vector3.UnitX, facing );
		var standing = Paths.Norm( model ).Equals( "models/vehicles/prisoner_pod_inner.mdl", StringComparison.OrdinalIgnoreCase );
		var pose = "";
		if ( scan.Read( "models/m_anm.mdl" ) is { } players && BonePose.Pose( players, scan.Read( "models/m_anm.ani" ), standing ? "drive_pd" : "sit_rollercoaster" ) is { } joints
			&& poseJoints.All( j => joints.ContainsKey( "ValveBiped.Bip01_" + j ) ) )
			pose = string.Join( ' ', poseJoints.Select( j => joints["ValveBiped.Bip01_" + j] ).Select( v => $"{F( v.X )} {F( v.Y )} {F( v.Z )}" ) );
		return Component( "MpPrtPod", ("TargetName", K( "targetname" ) ?? ""), ("Seat", V3( seat )), ("SeatYaw", MathF.Atan2( ahead.Y, ahead.X ) * 180 / MathF.PI), ("Pose", pose),
			("Locked", K( "vehiclelocked" ) == "1"), ("StartDisabled", K( "StartDisabled" ) == "1"), ("Usable", K( "solid" ) != "0"),
			("PlayerOn", Outputs( e, "PlayerOn" )), ("PlayerOff", Outputs( e, "PlayerOff" )) );
	}

	/// <summary>An infodecal: the decal texture laid flat on the closest world face, aligned to that face's texture axes like Source does.</summary>
	/// <summary>The map face a decal or overlay at this point sits on: the closest face whose plane passes within 16
	/// units of it and whose bounds contain it.</summary>
	static int SurfaceFaceAt( BspWorld world, Vector3 origin )
	{
		var best = -1; var bestDist = 16f;
		for ( var f = 0; f < world.Faces.Length; f++ )
		{
			var face = world.Faces[f];
			if ( face.DispInfo >= 0 ) continue;
			var pl = world.Planes[face.Plane];
			var d = MathF.Abs( Vector3.Dot( pl.Normal, origin ) - pl.Dist );
			if ( d >= bestDist ) continue;
			var mat = world.MaterialOf( face.TexInfo );
			if ( mat.StartsWith( "tools/" ) ) continue;
			var pts = world.FaceVertices( f );
			var min = pts.Aggregate( Vector3.Min ) - new Vector3( 1 ); var max = pts.Aggregate( Vector3.Max ) + new Vector3( 1 );
			if ( origin.X < min.X - 16 || origin.Y < min.Y - 16 || origin.Z < min.Z - 16 || origin.X > max.X + 16 || origin.Y > max.Y + 16 || origin.Z > max.Z + 16 ) continue;
			best = f; bestDist = d;
		}
		return best;
	}

	static JsonObject? Decal( BspWorld world, ScanResult scan, MaterialConverter mats, string texture, Vector3 origin, bool lit )
	{
		var material = Paths.Norm( texture );
		var vmtData = scan.Read( Paths.WithExt( "materials/" + material, ".vmt" ) );
		if ( vmtData is null ) return null;
		var (_, kv) = Scanner.ParseVmt( System.Text.Encoding.UTF8.GetString( vmtData ) );
		var scale = kv.TryGetValue( "$decalscale", out var ds ) && float.TryParse( ds, Inv, out var dsv ) && dsv > 0 ? dsv : 1f;
		int tw = 128, th = 128;
		if ( kv.TryGetValue( "$basetexture", out var bt ) && scan.Read( Paths.WithExt( "materials/" + bt, ".vtf" ) ) is { Length: > 20 } vtf )
		{
			tw = BitConverter.ToUInt16( vtf, 16 ); th = BitConverter.ToUInt16( vtf, 18 );
		}
		var w = tw * scale; var h = th * scale;

		var best = SurfaceFaceAt( world, origin );
		if ( best < 0 ) return null;
		var bf = world.Faces[best];
		var plane = world.Planes[bf.Plane];
		var n = plane.Normal;
		// Source's R_DecalComputeBasis for a static decal: u is the texture's right, v its down
		Vector3 u, v;
		if ( MathF.Abs( n.Z ) > 0.70710678f )
		{
			u = Vector3.UnitX;
			v = Vector3.Cross( u, n );
			u = Vector3.Cross( n, v );
		}
		else
		{
			v = -Vector3.UnitZ;
			u = Vector3.Cross( n, v );
			v = Vector3.Cross( u, n );
		}
		u = Vector3.Normalize( u ); v = Vector3.Normalize( v );
		var c = origin - n * (Vector3.Dot( n, origin ) - plane.Dist) + n * 0.5f;
		var pts4 = new List<Vector3> { c - u * w / 2 - v * h / 2, c - u * w / 2 + v * h / 2, c + u * w / 2 + v * h / 2, c + u * w / 2 - v * h / 2 };
		var uvs = new List<Vector3> { new( 0, 0, 0 ), new( 0, 1, 0 ), new( 1, 1, 0 ), new( 1, 0, 0 ) };
		if ( Vector3.Dot( Vector3.Cross( pts4[1] - pts4[0], pts4[2] - pts4[0] ), n ) < 0 ) { pts4.Reverse(); uvs.Reverse(); }
		// as in Source, a decal changes the colour of the surface it sits on, which is then lit like the surface (by
		// its lightmap): s&box's projected decals do exactly that
		if ( lit && ProjectedDecal( "decal " + Path.GetFileName( material ), material, c - n * 0.5f, n, u, v, w, h, mats, null ) is { } pd ) return pd;
		var poly = new Poly { Points = pts4, Material = material, UAxis = Vector3.UnitX, VAxis = Vector3.UnitY, Scale = Vector2.One, Offset = Vector2.Zero, TexWidth = 1, TexHeight = 1, UvPoints = uvs,
			LightFace = best, PlaneIndex = bf.Plane, LightPoints = pts4.Select( q => q - n * 0.5f ).ToList() };
		return SurfaceMarkObject( "decal " + Path.GetFileName( material ), poly, mats, lit );
	}

	/// <summary>An overlay whose four corners make a rectangle along its own axes: its centre and size there.</summary>
	static (Vector2 Center, Vector2 Size)? OverlayRect( BspWorld.Overlay ov, Vector3 bu, Vector3 bv )
	{
		if ( ov.UvPoints.Length != 4 ) return null;
		var xs = ov.UvPoints.Select( p => p.X ).ToList(); var ys = ov.UvPoints.Select( p => p.Y ).ToList();
		float x0 = xs.Min(), x1 = xs.Max(), y0 = ys.Min(), y1 = ys.Max();
		if ( x1 - x0 < 1 || y1 - y0 < 1 ) return null;
		foreach ( var p in ov.UvPoints )
			if ( MathF.Min( MathF.Abs( p.X - x0 ), MathF.Abs( p.X - x1 ) ) > 0.5f || MathF.Min( MathF.Abs( p.Y - y0 ), MathF.Abs( p.Y - y1 ) ) > 0.5f ) return null;
		// corner 0 at (U0,V0), 1 at (U0,V1), 2 at (U1,V1), 3 at (U1,V0): u must run along +x and v along +y
		var p0 = ov.UvPoints[0]; var p2 = ov.UvPoints[2];
		if ( !(p0.X < p2.X && p0.Y < p2.Y) ) return null;
		return (new Vector2( (x0 + x1) / 2, (y0 + y1) / 2 ), new Vector2( x1 - x0, y1 - y0 ));
	}

	/// <summary>A Source decal or overlay as an s&box projected decal (Sandbox.Decal with a .decal definition): it
	/// replaces the colour of the surface under it, which is then lit like that surface, as in Source. right/down are
	/// the texture's right and down on the surface; crop is the part of the texture used (u0, u1, v0, v1).</summary>
	static JsonObject? ProjectedDecal( string name, string material, Vector3 onSurface, Vector3 n, Vector3 right, Vector3 down, float width, float height,
		MaterialConverter mats, (float U0, float U1, float V0, float V1)? crop )
	{
		var vmat = mats.Get( material );
		var vmatPath = Path.Combine( assetsDir, vmat );
		if ( !File.Exists( vmatPath ) ) return null;
		var text = File.ReadAllText( vmatPath );
		var color = System.Text.RegularExpressions.Regex.Match( text, "TextureColor \"([^\"]+\\.tga)\"" );
		if ( !color.Success ) return null;
		var tex = color.Groups[1].Value;
		var shader = System.Text.RegularExpressions.Regex.Match( text, "// source: .*\\((\\w+)\\)" ).Groups[1].Value;
		var blend = shader is "decalmodulate" or "modulate" ? "Multiply" : text.Contains( "F_ADDITIVE_BLEND 1" ) ? "Additive" : "Alpha";
		int cl = 0, ct = 0, cr = 0, cb = 0;
		var cropKey = "";
		if ( crop is { } cp && (cp.U0 > 0.001f || cp.V0 > 0.001f || cp.U1 < 0.999f || cp.V1 < 0.999f) )
		{
			var (tw, th) = TgaSize( Path.Combine( assetsDir, tex ) );
			if ( tw <= 0 ) return null;
			float u0 = MathF.Min( cp.U0, cp.U1 ), u1 = MathF.Max( cp.U0, cp.U1 ), v0 = MathF.Min( cp.V0, cp.V1 ), v1 = MathF.Max( cp.V0, cp.V1 );
			if ( u0 < -0.001f || v0 < -0.001f || u1 > 1.001f || v1 > 1.001f ) return null; // tiled overlays stay meshes
			cl = (int)MathF.Round( u0 * tw ); cr = (int)MathF.Round( (1 - u1) * tw ); ct = (int)MathF.Round( v0 * th ); cb = (int)MathF.Round( (1 - v1) * th );
			cropKey = $"_c{cl}_{ct}_{cr}_{cb}";
		}
		// the decal projects along its forward (into the surface); its left and up span the texture, read right-way-up
		// by someone facing the surface. A mirrored basis can't be a rotation: flip the texture instead
		var fwd = Vector3.Normalize( -n );
		var up = Vector3.Normalize( -down );
		var left = Vector3.Cross( up, fwd );
		var mirror = Vector3.Dot( -left, right ) < 0;
		if ( mirror ) cropKey += "_m";
		var defRel = "decals/mapporter/" + Path.ChangeExtension( vmat, null ).Replace( "materials/", "" ) + cropKey + ".decal";
		var defPath = Path.Combine( assetsDir, defRel );
		var def = new JsonObject
		{
			["ColorTexture"] = new JsonObject
			{
				["$compiler"] = "texture", ["$source"] = "imagefile",
				["data"] = new JsonObject
				{
					["Lossless"] = false, ["FilePath"] = tex, ["MaxSize"] = 4096, ["ConvertHeightToNormals"] = false, ["NormalScale"] = 1, ["Rotate"] = 0,
					["FlipVertical"] = false, ["FlipHorizontal"] = mirror,
					["Cropping"] = new JsonObject { ["Left"] = cl, ["Top"] = ct, ["Right"] = cr, ["Bottom"] = cb },
					["Padding"] = new JsonObject { ["Left"] = 0, ["Top"] = 0, ["Right"] = 0, ["Bottom"] = 0 },
					["InvertColor"] = false, ["Tint"] = "1,1,1,1", ["Blur"] = 0, ["Sharpen"] = 0, ["Brightness"] = 1, ["Contrast"] = 1, ["Saturation"] = 1, ["Hue"] = 0,
					["Colorize"] = false, ["TargetColor"] = "1,1,1,1", ["CacheToDisk"] = true, ["FormatOverride"] = "RGBA8888",
				},
				["compiled"] = null,
			},
			["NormalTexture"] = null, ["RoughMetalOcclusionTexture"] = null, ["EmissiveTexture"] = null, ["EmissionEnergy"] = 1, ["HeightTexture"] = null,
			["ParallaxStrength"] = 1, ["CoverageAmount"] = 1, ["Tint"] = "1,1,1,1", ["BlendMode"] = blend, ["ColorMix"] = 1,
			["Width"] = 1, ["Height"] = 1, ["FilterMode"] = "Anisotropic", ["__references"] = new JsonArray(), ["__version"] = 0,
		};
		var json = def.ToJsonString( new JsonSerializerOptions { WriteIndented = true } );
		Directory.CreateDirectory( Path.GetDirectoryName( defPath )! );
		if ( !File.Exists( defPath ) || File.ReadAllText( defPath ) != json ) File.WriteAllText( defPath, json );
		var m = new Matrix4x4( fwd.X, fwd.Y, fwd.Z, 0, left.X, left.Y, left.Z, 0, up.X, up.Y, up.Z, 0, 0, 0, 0, 1 );
		var rot = Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( m ) );
		var go = GameObject( name, onSurface, rot );
		AddComponent( go, Component( "Sandbox.Decal",
			("AttenuationAngle", 1), ("ColorMix", 1), ("ColorTint", "1,1,1,1"), ("Decals", new JsonArray( defRel )), ("Depth", 4),
			("LifeTime", 0), ("Looped", false), ("Parallax", 1), ("Rotation", 0), ("Scale", 1), ("SequenceId", 0), ("SheetSequence", false),
			("Size", $"{F( width )},{F( height )}"), ("SortLayer", 0), ("Transient", false), ("__version", 3) ) );
		return go;
	}

	static (int W, int H) TgaSize( string path )
	{
		try
		{
			using var f = File.OpenRead( path );
			var hdr = new byte[18];
			if ( f.Read( hdr, 0, 18 ) < 18 ) return (0, 0);
			return (hdr[12] | (hdr[13] << 8), hdr[14] | (hdr[15] << 8));
		}
		catch { return (0, 0); }
	}

	/// <summary>A decal or overlay mesh, lightmapped from the map face under it when the map has GMod lighting.</summary>
	static JsonObject? SurfaceMarkObject( string name, Poly poly, MaterialConverter mats, bool lightmapped )
	{
		var lit = lightmapped && lightmapMeshes is not null && poly.LightFace >= 0;
		var mb = new MeshBuilder { Triangulate = lit };
		mb.Add( poly );
		if ( mb.IsEmpty ) return null;
		var c = mb.Center();
		var center = new Vector3( MathF.Round( c.X ), MathF.Round( c.Y ), MathF.Round( c.Z ) );
		if ( gmod is not null ) return GmodFaces( name, [poly], center, "Off" );
		var go = GameObject( name, center, Quaternion.Identity );
		var comp = MeshComp( mb.ToJson( center, mats.Get ), "None", "Off", true );
		comp["HideInGame"] = false;
		comp["RenderType"] = "Off";
		AddComponent( go, comp );
		if ( lit ) lightmapMeshes!.Add( new LightmapMesh( comp, 1, mb.LightTriangles( center ) ) );
		return go;
	}

	/// <summary>A prop_dynamic that plays its model's animations: one child per moving part, posed by MpPrtAnimProp.</summary>
	static JsonObject AnimatedProp( string name, Vector3 origin, Quaternion rot, AnimatedModel am, string defaultAnim, bool solid, string targetName, string onDone, Func<string, Vector3?, string?> envGroup,
		Func<int, Vector3, Quaternion, float, JsonObject[]?> gmodPart, float scale )
	{
		var go = GameObject( name, origin, rot );
		var start = am.Seqs.FirstOrDefault( q => q.Name.Equals( defaultAnim, StringComparison.OrdinalIgnoreCase ) )
			?? am.Seqs.FirstOrDefault( q => q.Name.StartsWith( "idle", StringComparison.OrdinalIgnoreCase ) );
		var lp = start?.Pos[0] ?? am.BindPos; var lr = start?.Rot[0] ?? am.BindRot;
		var n = am.Parents.Length;
		var wp = new Vector3[n]; var wr = new Quaternion[n];
		for ( var b = 0; b < n; b++ )
		{
			var par = am.Parents[b];
			if ( par >= 0 && par < b ) { wr[b] = Quaternion.Normalize( wr[par] * lr[b] ); wp[b] = wp[par] + Vector3.Transform( lp[b], wr[par] ); }
			else { wr[b] = Quaternion.Normalize( lr[b] ); wp[b] = lp[b]; }
		}
		foreach ( var (bone, vmdl) in am.Parts )
		{
			var part = GameObject( $"bone_{bone}", wp[bone], wr[bone] );
			// the whole model reflects one env_cubemap, the one by its lighting origin, but each side only what's in front of it:
			// a door between a lit room and the dark outside doesn't show the room's light outside
			if ( gmodPart( bone, wp[bone], wr[bone], scale ) is { } drawn ) AddComponents( part, drawn );
			else if ( am.Sides.TryGetValue( bone, out var sides ) && sides.Count > 0 )
				foreach ( var (facing, sideVmdl) in sides )
				{
					var side = GameObject( Path.GetFileNameWithoutExtension( sideVmdl ), Vector3.Zero, Quaternion.Identity );
					AddComponent( side, Component( "Sandbox.ModelRenderer", ("Model", sideVmdl), ("RenderType", "On"), ("Tint", "1,1,1,1"),
						("MaterialGroup", envGroup( sideVmdl, Vector3.Transform( facing, rot * wr[bone] ) )) ) );
					AddChild( part, side );
				}
			else AddComponent( part, Component( "Sandbox.ModelRenderer", ("Model", vmdl), ("RenderType", "On"), ("Tint", "1,1,1,1"), ("MaterialGroup", envGroup( vmdl, null )) ) );
			if ( solid ) AddComponent( part, Component( "Sandbox.ModelCollider", ("Model", vmdl), ("Static", false), ("IsTrigger", false) ) );
			AddChild( go, part );
		}
		var sb = new StringBuilder();
		string R( float v ) => (MathF.Abs( v ) < 1e-5f ? 0 : v).ToString( "0.####", Inv );
		foreach ( var q in am.Seqs )
		{
			if ( sb.Length > 0 ) sb.Append( '|' );
			sb.Append( q.Name ).Append( ';' ).Append( R( q.Fps ) ).Append( ';' ).Append( q.Loop ? 1 : 0 ).Append( ';' ).Append( q.Frames ).Append( ';' );
			var first = true;
			for ( var f = 0; f < q.Frames; f++ )
				for ( var b = 0; b < n; b++ )
				{
					var pp = q.Pos[f][b]; var rr = Quaternion.Normalize( q.Rot[f][b] );
					foreach ( var x in new[] { pp.X, pp.Y, pp.Z, rr.X, rr.Y, rr.Z, rr.W } ) { if ( !first ) sb.Append( ',' ); sb.Append( R( x ) ); first = false; }
				}
		}
		AddComponent( go, Component( "MpPrtAnimProp",
			("TargetName", targetName),
			("Parents", string.Join( ",", am.Parents )),
			("Animations", sb.ToString()),
			("DefaultAnimation", start?.Name ?? defaultAnim),
			("OnAnimationDone", onDone) ) );
		return go;
	}

	/// <summary>A color_correction's lookup table (32x32x32 RGB bytes, red fastest, whatever the file is called) as the
	/// 1024x32 strip MpPrtColorGrade draws with; its asset path, or null when the file isn't one.</summary>
	static string? ColorTable( ScanResult scan, string map, string? file, string assets )
	{
		if ( file is not { Length: > 0 } ) return null;
		var raw = scan.Read( Paths.Norm( file ) );
		if ( raw is null || raw.Length < 32 * 32 * 32 * 3 ) return null;
		var strip = new byte[1024 * 32 * 4];
		for ( var b = 0; b < 32; b++ )
			for ( var g = 0; g < 32; g++ )
				for ( var r = 0; r < 32; r++ )
				{
					var from = ((b * 32 + g) * 32 + r) * 3; var to = (g * 1024 + b * 32 + r) * 4;
					strip[to] = raw[from]; strip[to + 1] = raw[from + 1]; strip[to + 2] = raw[from + 2]; strip[to + 3] = 255;
				}
		var rel = $"maps/{map}/{map}_cc_{Path.GetFileNameWithoutExtension( file ).ToLowerInvariant()}.txt";
		var path = Path.Combine( assets, rel );
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		File.WriteAllText( path, Convert.ToBase64String( strip ) );
		return rel;
	}

	/// <summary>How the finished picture reaches the screen. s&box's own camera applies a film curve (AgX), an exposure of up
	/// to 3x and bloom, which wash bright colours out to white. GMod shows an LDR map's light as it is, and an HDR map's
	/// times an auto exposure (env_tonemap_controller's range), both clipped at white.</summary>
	static JsonObject Display( bool hdr, List<Dictionary<string, List<string>>> ents, bool colorCorrection, bool glows, bool mirrors )
	{
		float min = 1, max = 1;
		if ( hdr )
		{
			// the engine's mat_autoexposure_min and _max, unless the map sets its own as it starts
			min = 0.5f; max = 2;
			foreach ( var e in ents )
			{
				if ( !e.TryGetValue( "classname", out var c ) || c.Count == 0 || c[0] != "logic_auto" ) continue;
				foreach ( var o in e.Where( kv => kv.Key.StartsWith( "On", StringComparison.OrdinalIgnoreCase ) ).SelectMany( kv => kv.Value ) )
				{
					var p = o.Split( o.Contains( '\x1b' ) ? '\x1b' : ',' );
					if ( p.Length < 3 || !float.TryParse( p[2], System.Globalization.NumberStyles.Float, Inv, out var v ) || v <= 0 ) continue;
					if ( p[1].Equals( "SetAutoExposureMin", StringComparison.OrdinalIgnoreCase ) ) min = v;
					else if ( p[1].Equals( "SetAutoExposureMax", StringComparison.OrdinalIgnoreCase ) ) max = v;
				}
			}
			max = Math.Max( min, max );
		}
		var go = GameObject( "Display", Vector3.Zero, Quaternion.Identity );
		AddComponent( go, Component( "Sandbox.PostProcessVolume", ("SceneVolume", new JsonObject { ["Type"] = "Infinite" }), ("Priority", 0), ("BlendWeight", 1), ("EditorPreview", true) ) );
		AddComponent( go, Component( "Sandbox.Tonemapping", ("__version", 3), ("Mode", "Linear"), ("ExposureMethod", "RGB"), ("AutoExposureEnabled", hdr),
			("MinimumExposure", min), ("MaximumExposure", max), ("ExposureCompensation", 0), ("Rate", 1) ) );
		if ( !hdr ) AddComponent( go, Component( "Sandbox.Bloom", ("__version", 1), ("Strength", 0) ) );
		if ( mirrors ) AddComponent( go, Component( "MpPrtMirrors" ) );
		if ( glows ) AddComponent( go, Component( "MpPrtGlows" ) );
		if ( colorCorrection ) AddComponent( go, Component( "MpPrtColorGrade" ) );
		return go;
	}

	static bool Invisible( string vmat ) => vmat.StartsWith( "materials/tools/" ) && vmat != "materials/tools/toolsblack.vmat";

	static JsonObject MeshComp( JsonObject mesh, string collision, string render, bool isStatic ) =>
		Component( "Sandbox.MeshComponent", ("Collision", collision), ("Color", "1,1,1,1"), ("HideInGame", render == "Off"), ("IsTrigger", false), ("Mesh", mesh), ("RenderType", render), ("SmoothingAngle", 40), ("Static", isStatic) );

	/// <summary>A flat, level outline as rectangles (s&box's water is a box): one when it is a rectangle, at any turn, else
	/// strips that follow it.</summary>
	static IEnumerable<(Vector3 Centre, Vector2 Size, float Yaw)> LevelRectangles( List<Vector3> pts )
	{
		var z = pts[0].Z;
		if ( pts.Count == 4 )
		{
			Vector3 a = pts[1] - pts[0], b = pts[2] - pts[1], c = pts[3] - pts[2];
			if ( MathF.Abs( Vector3.Dot( Vector3.Normalize( a ), Vector3.Normalize( b ) ) ) < 0.001f && (a + c).Length() < 0.5f )
			{
				// along an axis: no turn, so the sizes simply swap
				if ( MathF.Abs( a.X ) < 0.01f || MathF.Abs( a.Y ) < 0.01f )
				{
					Vector3 lo = pts.Aggregate( Vector3.Min ), hi = pts.Aggregate( Vector3.Max );
					yield return ((lo + hi) / 2, new Vector2( hi.X - lo.X, hi.Y - lo.Y ), 0);
				}
				else yield return ((pts[0] + pts[2]) / 2, new Vector2( a.Length(), b.Length() ), MathF.Atan2( a.Y, a.X ) * 180 / MathF.PI);
				yield break;
			}
		}
		float x0 = pts.Min( p => p.X ), x1 = pts.Max( p => p.X );
		var strips = Math.Clamp( (int)MathF.Ceiling( (x1 - x0) / 64 ), 1, 16 );
		for ( var i = 0; i < strips; i++ )
		{
			float l = x0 + (x1 - x0) * i / strips, r = x0 + (x1 - x0) * (i + 1) / strips, mid = (l + r) / 2;
			float lo = float.MaxValue, hi = float.MinValue;
			for ( var k = 0; k < pts.Count; k++ )
			{
				var p = pts[k]; var q = pts[(k + 1) % pts.Count];
				if ( (p.X <= mid) == (q.X <= mid) ) continue;
				var y = p.Y + (q.Y - p.Y) * (mid - p.X) / (q.X - p.X);
				lo = MathF.Min( lo, y ); hi = MathF.Max( hi, y );
			}
			if ( hi > lo ) yield return (new Vector3( mid, (lo + hi) / 2, z ), new Vector2( r - l, hi - lo ), 0);
		}
	}

	/// <summary>One brush. Tool faces (nodraw, clip, skybox...) are kept for collision but never drawn:
	/// a brush that mixes them gets a hidden collision mesh plus a visible child mesh without them.</summary>
	static JsonObject? BrushObject( string name, List<Poly> polys, MaterialConverter mats, bool water, Vector3? relativeTo = null, bool isStatic = true, bool collisionOnly = false, bool castShadows = false, float lightmapScale = 0, bool separate = false, bool noCollision = false )
	{
		var lightmapped = lightmapScale > 0 && lightmapMeshes is not null && !collisionOnly && polys.All( p => !Invisible( mats.Get( p.Material ) ) );
		var mb = new MeshBuilder { Triangulate = lightmapped, Separate = separate };
		foreach ( var p in polys ) mb.Add( p );
		if ( mb.IsEmpty ) return null;
		if ( !separate && !mb.IsManifold() )
		{
			// a brush whose welded corners make a bowtie: keep each face's own corners instead
			mb = new MeshBuilder { Triangulate = lightmapped, Separate = true };
			foreach ( var p in polys ) mb.Add( p );
			if ( mb.IsEmpty ) return null;
		}
		var center = relativeTo ?? mb.Center();
		center = new Vector3( MathF.Round( center.X ), MathF.Round( center.Y ), MathF.Round( center.Z ) );
		var go = GameObject( name, center, Quaternion.Identity );
		var collision = water || noCollision ? "None" : "Mesh";
		if ( collisionOnly )
		{
			AddComponent( go, MeshComp( mb.ToJson( center, mats.Get ), collision, castShadows ? "ShadowsOnly" : "Off", isStatic ) );
			return go;
		}
		var visible = polys.Where( p => !Invisible( mats.Get( p.Material ) ) ).ToList();
		if ( visible.Count == polys.Count )
		{
			var comp = MeshComp( mb.ToJson( center, mats.Get ), collision, "On", isStatic );
			AddComponent( go, comp );
			if ( lightmapped ) lightmapMeshes!.Add( new LightmapMesh( comp, lightmapScale, mb.LightTriangles( center ) ) );
			return go;
		}
		AddComponent( go, MeshComp( mb.ToJson( center, mats.Get ), collision, "Off", isStatic ) );
		if ( visible.Count > 0 )
		{
			var vb = new MeshBuilder();
			foreach ( var p in visible ) vb.Add( p );
			if ( !vb.IsEmpty )
			{
				var child = GameObject( "visible", Vector3.Zero, Quaternion.Identity );
				AddComponent( child, MeshComp( vb.ToJson( center, mats.Get ), "None", "On", isStatic ) );
				AddChild( go, child );
			}
		}
		return go;
	}

	static Quaternion FromDirection( Vector3 dir )
	{
		dir = Vector3.Normalize( dir );
		var yaw = MathF.Atan2( dir.Y, dir.X ) * 180 / MathF.PI;
		var pitch = MathF.Asin( Math.Clamp( -dir.Z, -1, 1 ) ) * 180 / MathF.PI;
		return FromAngles( pitch, yaw, 0 );
	}

	/// <summary>A compiled Source light as an s&box light. Source stores linear colour and 1/(c + l*d + q*d^2) falloff.</summary>
	static JsonObject? WorldLightObject( BspWorld.WorldLight l, BspWorld.WorldLight ambient )
	{
		const float LightScale = 1.0f; // calibrate against GMod screenshots
		var c = l.Intensity * LightScale;
		var colorStr = $"{F( c.X )},{F( c.Y )},{F( c.Z )},1";
		var maxI = MathF.Max( l.Intensity.X, MathF.Max( l.Intensity.Y, l.Intensity.Z ) );
		float RadiusFor( float threshold )
		{
			if ( l.Radius > 0 ) return l.Radius;
			// distance where the light falls to `threshold`: c + l d + q d^2 = maxI / threshold
			var target = maxI / threshold - l.Constant;
			if ( l.Quadratic > 1e-9f ) return MathF.Max( 32, (-l.Linear + MathF.Sqrt( l.Linear * l.Linear + 4 * l.Quadratic * MathF.Max( 0, target ) )) / (2 * l.Quadratic) );
			if ( l.Linear > 1e-9f ) return MathF.Max( 32, target / l.Linear );
			return 2048;
		}
		switch ( l.Type )
		{
			case 1: // point
			case 0: // emissive surface
			{
				var go = GameObject( l.Type == 0 ? "surface light" : "light", l.Origin, Quaternion.Identity, "light_point,light" );
				// Source's own falloff, 1 / (c + l d + q d^2): s&box's point light takes the same three terms (its
				// quadratic one in units of 1/10000)
				AddComponent( go, Component( "Sandbox.PointLight", ("LightColor", colorStr), ("Radius", Math.Min( 4096, RadiusFor( 0.01f ) )),
					("ConstantAttenuation", l.Constant), ("LinearAttenuation", l.Linear), ("Attenuation", l.Quadratic * 10000f), ("Shadows", false), ("MixedShadows", false) ) );
				return go;
			}
			case 2: // spot
			{
				var go = GameObject( "light_spot", l.Origin, FromDirection( l.Normal ), "light_spot,light" );
				var inner = MathF.Acos( Math.Clamp( l.StopDot, -1, 1 ) ) * 180 / MathF.PI;
				var outer = MathF.Acos( Math.Clamp( l.StopDot2, -1, 1 ) ) * 180 / MathF.PI;
				AddComponent( go, Component( "Sandbox.SpotLight", ("LightColor", colorStr), ("Radius", Math.Min( 4096, RadiusFor( 0.01f ) )), ("ConeInner", inner), ("ConeOuter", Math.Max( outer, inner )), ("Attenuation", 1.5f), ("Shadows", false), ("MixedShadows", false) ) );
				return go;
			}
			case 3: // sun (light_environment)
			{
				var go = GameObject( "Sun", l.Origin, FromDirection( l.Normal ), "light_directional,light" );
				var a = ambient.Intensity;
				// with GMod's lightmaps the sun's shadows are already baked in; realtime ones only add acne on top
				AddComponent( go, Component( "Sandbox.DirectionalLight", ("LightColor", colorStr), ("Shadows", lightmapMeshes is null), ("MixedShadows", lightmapMeshes is null), ("SkyColor", $"{F( a.X )},{F( a.Y )},{F( a.Z )},1") ) );
				return go;
			}
			default: return null; // 5 = sky ambient, folded into the sun
		}
	}

	static string AmbientColor( string? s )
	{
		var l = (s ?? "120 140 160 40").Split( ' ', StringSplitOptions.RemoveEmptyEntries ).Select( x => float.TryParse( x, Inv, out var f ) ? f : 0 ).ToList();
		while ( l.Count < 4 ) l.Add( 40 );
		var k = l[3] / 200f;
		return $"{F( l[0] / 255f * k )},{F( l[1] / 255f * k )},{F( l[2] / 255f * k )},1";
	}
}

readonly record struct Box( Vector3 Min, Vector3 Max )
{
	public bool Contains( Vector3 p ) => p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X <= Max.X && p.Y <= Max.Y && p.Z <= Max.Z;
}
