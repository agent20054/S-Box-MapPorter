using System.Text;
using System.Text.RegularExpressions;

namespace MapPorter;

sealed class ScanResult
{
	public required Bsp Bsp;
	public required List<ContentSource> Sources;
	public readonly SortedDictionary<string, string> Need = new( StringComparer.Ordinal ); // path -> why
	public readonly List<string> Missing = [];
	public readonly Dictionary<ContentSource, List<string>> BySource = [];
	public List<string> Invisible = [];

	public ContentSource? Find( string p ) => Sources.FirstOrDefault( s => s.Contains( p ) );
	public byte[]? Read( string p )
	{
		foreach ( var s in Sources )
			if ( s.Contains( p ) && s.Read( p ) is { } d ) return d;
		return null;
	}
}

static class Scanner
{
	static readonly HashSet<string> VmtTextureKeys = [
		"$basetexture", "$basetexture2", "$basetexture3", "$basetexture4", "$bumpmap", "$bumpmap2", "$normalmap", "$normalmap2",
		"$envmapmask", "$detail", "$detail2", "$blendmodulatetexture", "$selfillummask", "$phongexponenttexture",
		"$lightwarptexture", "$ambientoccltexture", "$texture2", "$iris", "$corneatexture", "$dudvmap", "$refracttexture",
		"$tintmasktexture", "$emissiveblendtexture", "$emissiveblendbasetexture", "$emissiveblendflowtexture",
		"$fleshinteriortexture", "$fleshbordertexture1d", "$fleshnormaltexture", "$fleshsubsurfacetexture", "$fleshcubetexture",
		"$masks1", "$masks2", "$basenormalmap", "$hdrbasetexture", "$hdrcompressedtexture", "$flowmap", "$flow_noise_texture",
		"$reflecttexture"];

	static readonly HashSet<string> SoundKeys = [
		"message", "noise", "noise1", "noise2", "startsound", "stopsound", "movesound", "soundname", "sound", "closesound",
		"opensound", "lockedsound", "unlockedsound", "movepingsound", "soundmovename", "soundstartname", "soundstopname"];

	static readonly HashSet<string> MaterialKeys = ["texture", "material", "spritename", "overlaymaterial", "ropematerial", "decal"];

	public static (string Shader, Dictionary<string, string> Kv) ParseVmt( string text )
	{
		var kv = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var root = KvNode.Parse( text );
		var shaderNode = root.Children.FirstOrDefault( c => c.Children.Count > 0 || c.Value is null );
		if ( shaderNode is null ) return ("", kv);
		// values the engine only takes on some hardware win over the plain ones: a ">=DX90" block, and "srgb?$key" (blending in
		// linear space). Any PC that runs GMod today has both. "hdr?" and "ldr?" depend on the map and are left out.
		void Conditional( string key, string value )
		{
			kv[key] = value;
			kv["mapporter_conditional"] = "1";
		}
		void Scroll( KvNode proxies )
		{
			foreach ( var p in proxies.Children )
				if ( p.Key.Equals( "TextureScroll", StringComparison.OrdinalIgnoreCase ) && p.Get( "texturescrollvar" ) is { } sv
					&& sv.Equals( "$bumptransform", StringComparison.OrdinalIgnoreCase ) && p.Get( "texturescrollrate" ) is { } rate )
					kv["mapporter_bumpscroll"] = rate;
		}
		foreach ( var c in shaderNode.Children )
		{
			if ( c.Key.Equals( "proxies", StringComparison.OrdinalIgnoreCase ) ) { Scroll( c ); continue; }
			if ( c.Value is null && Regex.IsMatch( c.Key, @"^>=?\s*dx(8|9)\d*(_20b)?$", RegexOptions.IgnoreCase ) )
			{
				foreach ( var r in c.Children )
					if ( r.Value is not null ) Conditional( r.Key.ToLowerInvariant(), r.Value );
					else if ( r.Key.Equals( "proxies", StringComparison.OrdinalIgnoreCase ) ) Scroll( r );
				continue;
			}
			if ( c.Value is not null && c.Key.StartsWith( "srgb?", StringComparison.OrdinalIgnoreCase ) ) { Conditional( c.Key[5..].ToLowerInvariant(), c.Value ); continue; }
			if ( c.Value is not null ) kv.TryAdd( c.Key.ToLowerInvariant(), c.Value );
			else if ( c.Key.Equals( "replace", StringComparison.OrdinalIgnoreCase ) || c.Key.Equals( "insert", StringComparison.OrdinalIgnoreCase ) )
				foreach ( var r in c.Children ) if ( r.Value is not null ) kv[r.Key.ToLowerInvariant()] = r.Value;
		}
		return (shaderNode.Key.ToLowerInvariant(), kv);
	}

	/// <summary>(cdmaterials folders, texture names) from an MDL's studiohdr_t.</summary>
	public static (List<string> Cds, List<string> Textures) MdlMaterials( byte[] d )
	{
		if ( d.Length < 220 || d[0] != 'I' || d[1] != 'D' || d[2] != 'S' || d[3] != 'T' ) return ([], []);
		string CStr( int at )
		{
			if ( at < 0 || at >= d.Length ) return "";
			var end = Array.IndexOf( d, (byte)0, at );
			return Encoding.UTF8.GetString( d, at, (end < 0 ? d.Length : end) - at );
		}
		int numTex = BitConverter.ToInt32( d, 204 ), texIdx = BitConverter.ToInt32( d, 208 );
		int numCd = BitConverter.ToInt32( d, 212 ), cdIdx = BitConverter.ToInt32( d, 216 );
		var tex = new List<string>();
		for ( var i = 0; i < Math.Clamp( numTex, 0, 4096 ) && texIdx + i * 64 + 4 <= d.Length; i++ )
		{
			var b = texIdx + i * 64;
			tex.Add( Paths.Norm( CStr( b + BitConverter.ToInt32( d, b ) ) ) );
		}
		var cds = new List<string>();
		for ( var i = 0; i < Math.Clamp( numCd, 0, 256 ) && cdIdx + i * 4 + 4 <= d.Length; i++ )
			cds.Add( Paths.Norm( CStr( BitConverter.ToInt32( d, cdIdx + i * 4 ) ) ) );
		return (cds, tex);
	}

	/// <summary>The textures a model's meshes draw with in the skins the map gives it. A model may also name materials for
	/// other skins that were never shipped (GMod's own concrete barriers do), and those aren't missing.</summary>
	static HashSet<string> UsedTextures( byte[] d, List<string> all, IEnumerable<int> skinsPlaced )
	{
		try
		{
			int Int( int at ) => BitConverter.ToInt32( d, at );
			int refs = Int( 220 ), families = Int( 224 ), skins = Int( 228 ), parts = Int( 232 ), partAt = Int( 236 );
			var used = new SortedSet<int>();
			// a skin the model doesn't have draws as the first one
			var placed = skinsPlaced.Select( k => k >= 0 && k < families ? k : 0 ).DefaultIfEmpty( 0 ).Distinct().ToList();
			for ( var i = 0; i < parts; i++ )
			{
				var part = partAt + i * 16;
				for ( var j = 0; j < Int( part + 4 ); j++ )
				{
					var model = part + Int( part + 12 ) + j * 148;
					for ( var k = 0; k < Int( model + 72 ); k++ )
					{
						var material = Int( model + Int( model + 76 ) + k * 116 );
						if ( material < 0 || material >= refs ) { used.Add( material ); continue; }
						foreach ( var f in placed )
							used.Add( BitConverter.ToInt16( d, skins + (f * refs + material) * 2 ) );
					}
				}
			}
			// anything unexpected in the file: list everything it names
			return used.Count == 0 || used.Min < 0 || used.Max >= all.Count ? [.. all] : used.Select( i => all[i] ).ToHashSet();
		}
		catch ( Exception e ) when ( e is ArgumentException or IndexOutOfRangeException ) { return [.. all]; }
	}

	public static ScanResult Scan( string bspPath, List<ContentSource> extra )
	{
		var bsp = new Bsp( bspPath );
		var r = new ScanResult { Bsp = bsp, Sources = [new PakSource( bsp ), .. extra] };
		var queue = new Stack<string>();
		void Want( string p, string why )
		{
			if ( p.Length > 0 && r.Need.TryAdd( p, why ) ) queue.Push( p );
		}

		var ents = bsp.Entities();
		var world = ents.Count > 0 ? ents[0] : [];
		foreach ( var m in bsp.BrushMaterials() ) Want( Paths.WithExt( "materials/" + m, ".vmt" ), "brush face" );
		foreach ( var sky in world.GetValueOrDefault( "skyname" ) ?? [] )
			foreach ( var side in new[] { "rt", "lf", "bk", "ft", "up", "dn" } )
				Want( Paths.Norm( $"materials/skybox/{sky}{side}.vmt" ), "skybox" );
		foreach ( var dm in world.GetValueOrDefault( "detailmaterial" ) ?? [] )
			Want( Paths.WithExt( "materials/" + dm, ".vmt" ), "detail sprites" );

		var skins = new Dictionary<string, HashSet<int>>( StringComparer.Ordinal ); // model -> the skins the map places it in
		void Placed( string model, int skin )
		{
			if ( !skins.TryGetValue( model, out var set ) ) skins[model] = set = [];
			set.Add( skin );
		}
		foreach ( var sp in bsp.StaticPropInstances() ) Placed( Paths.Norm( sp.Model ), sp.Skin );
		foreach ( var e in ents )
			if ( e.GetValueOrDefault( "model" )?.FirstOrDefault() is { } em )
				Placed( Paths.Norm( em ), int.TryParse( e.GetValueOrDefault( "skin" )?.FirstOrDefault(), out var es ) ? es : 0 );

		foreach ( var e in ents )
		{
			var cls = (e.GetValueOrDefault( "classname" )?.FirstOrDefault() ?? "").ToLowerInvariant();
			foreach ( var (k, values) in e )
				foreach ( var v in values )
				{
					var lv = Paths.Norm( v );
					if ( lv.EndsWith( ".mdl" ) ) Want( lv, $"entity {cls}" );
					else if ( (lv.EndsWith( ".wav" ) || lv.EndsWith( ".mp3" ) || lv.EndsWith( ".ogg" )) && (SoundKeys.Contains( k ) || k.Contains( "sound" )) )
						Want( "sound/" + lv.TrimStart( '*', '#', '@', '<', '>', '^', ')', '}', '$', '!', '?' ), $"entity {cls}" );
					else if ( MaterialKeys.Contains( k ) && lv.Length > 0 && !lv.StartsWith( '*' ) && !int.TryParse( lv, out _ ) )
					{
						var ext = Path.GetExtension( lv );
						if ( ext is ".vmt" or "" ) Want( Paths.WithExt( "materials/" + lv, ".vmt" ), $"entity {cls}" );
						else if ( ext == ".spr" ) Want( "materials/" + lv[..^4] + ".vmt", $"entity {cls}" );
					}
				}
		}
		foreach ( var p in bsp.StaticProps() ) Want( p, "static prop" );

		while ( queue.Count > 0 )
		{
			var p = queue.Pop();
			if ( p.EndsWith( ".mdl" ) )
			{
				var stem = p[..^4];
				Want( stem + ".vvd", "model data" );
				if ( !new[] { ".dx90.vtx", ".dx80.vtx", ".sw.vtx", ".vtx" }.Any( e => r.Find( stem + e ) is not null ) )
					Want( stem + ".dx90.vtx", "model data" );
				if ( r.Read( p ) is { } data )
				{
					var (cds, texs) = MdlMaterials( data );
					var used = UsedTextures( data, texs, skins.GetValueOrDefault( p ) ?? [] );
					foreach ( var t in texs )
					{
						var candidates = (cds.Count > 0 ? cds : [""]).Select( cd => Paths.Norm( $"materials/{cd}/{t}.vmt" ) ).ToList();
						if ( candidates.FirstOrDefault( c => r.Find( c ) is not null ) is { } found ) Want( found, $"model {p}" );
						else if ( used.Contains( t ) ) Want( candidates[0], $"model {p}" );
					}
				}
			}
			else if ( p.EndsWith( ".vmt" ) && r.Read( p ) is { } vmt )
			{
				var (shader, kv) = ParseVmt( Encoding.UTF8.GetString( vmt ) );
				if ( shader == "patch" && kv.TryGetValue( "include", out var inc ) ) Want( Paths.Norm( inc ), $"patched by {p}" );
				foreach ( var (k, v) in kv )
				{
					if ( v.Length == 0 ) continue;
					if ( VmtTextureKeys.Contains( k ) && !v.StartsWith( "_rt_" ) && !v.StartsWith( "env_cubemap", StringComparison.OrdinalIgnoreCase ) )
						Want( Paths.WithExt( "materials/" + v, ".vtf" ), $"texture of {p}" );
					else if ( k == "$envmap" && !v.Equals( "env_cubemap", StringComparison.OrdinalIgnoreCase ) )
						Want( Paths.WithExt( "materials/" + v, ".vtf" ), $"envmap of {p}" );
					else if ( k is "$bottommaterial" or "$underwateroverlay" )
						Want( Paths.WithExt( "materials/" + v, ".vmt" ), $"water of {p}" );
				}
			}
		}

		var cubemapPatch = new Regex( @"^materials/maps/[^/]+/(.*)_-?\d+_-?\d+_-?\d+\.vmt$" );
		foreach ( var p in r.Need.Keys )
		{
			var s = r.Find( p );
			if ( s is null && cubemapPatch.Match( p ) is { Success: true } mm ) s = r.Find( "materials/" + mm.Groups[1].Value + ".vmt" );
			if ( s is null ) r.Missing.Add( p );
			else
			{
				if ( !r.BySource.TryGetValue( s, out var list ) ) r.BySource[s] = list = [];
				list.Add( p );
			}
		}
		r.Invisible = r.Sources.Where( s => !s.VisibleToMount ).SelectMany( s => r.BySource.GetValueOrDefault( s ) ?? [] ).ToList();
		return r;
	}

	public static void Report( ScanResult r, Action<string> w )
	{
		var bsp = r.Bsp;
		w( $"Map: {bsp.Name}  (BSP version {bsp.Version}, {bsp.Size / 1e6:F1} MB)" );
		w( $"Assets needed: {r.Need.Count}" );
		var gmod = 0;
		foreach ( var s in r.Sources )
		{
			var n = r.BySource.GetValueOrDefault( s )?.Count ?? 0;
			if ( n == 0 ) continue;
			if ( s.Label.StartsWith( "GMod" ) ) { gmod += n; continue; }
			w( $"  {n,6}  {s.Label}{(s.VisibleToMount ? "" : "   <- s&box's GMod mount can't see these, so they get packed")}" );
		}
		if ( gmod > 0 ) w( $"  {gmod,6}  your Garry's Mod install (s&box's GMod mount already sees these)" );
		w( $"  {r.Missing.Count,6}  MISSING everywhere" );
		if ( r.Invisible.Count > 0 )
		{
			w( "" );
			w( "Found only outside GMod (will be packed):" );
			foreach ( var p in r.Invisible ) w( "  " + p );
		}
		if ( r.Missing.Count > 0 )
		{
			w( "" );
			w( "Missing (and where they're used):" );
			foreach ( var p in r.Missing ) w( $"  {p}    [{r.Need[p]}]" );
		}
	}
}
