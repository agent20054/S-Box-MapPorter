using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>
/// "props" mode: turns GMod models into spawnable s&box props (physics hull, so they fall and can be picked up) inside an
/// s&box project, and writes the gamemode prop lists (content/proplists/*.proplist) so they show in the Q menu's Props tab.
/// Targets: a content folder (every .mdl under its models/ folder) or .bsp maps (every model the map uses).
/// </summary>
static class PropPack
{
	public sealed class Options
	{
		public bool FlipNormalGreen = true;
		/// <summary>Valve models (HL2, CS:S and GMod's own VPKs): Include, Skip or Only.</summary>
		public string Valve = "include";
		public string? ListId, ListName;
		public int SortOrder = 100;
		/// <summary>Split a big list into one list per sub-folder once it has more than this many props.</summary>
		public int SplitOver = 60;
		/// <summary>Model path prefixes left out (already in another pack).</summary>
		public List<string> Exclude = [];
	}

	/// <summary>Content the GMod install ships in its VPKs: Valve's games and GMod's own models.</summary>
	public static bool IsValve( ContentSource? s ) => s is not null && s.Label.StartsWith( "GMod " ) && s.Label.EndsWith( ".vpk", StringComparison.OrdinalIgnoreCase );

	/// <summary>HL2 / episodes / CS:S model folders: Valve's even when a map or addon ships its own copy.</summary>
	static readonly Regex ValvePath = new( @"^models/(props_(animated|borealis|buildings|c17|canal|citizen_tech|combine|debris|docks|doors|equipment|foliage|forest|fortifications|gameplay|interiors|junk|lab|lighting|mining|outland|pipes|radiostation|rooftop|silo|trainstation|vehicles|wasteland|hive|coalmines|wasteland)/|props/(cs_|de_)|combine_|vehicles/|items/|weapons/|humans/|gibs/)", RegexOptions.Compiled );

	static readonly Regex Hidden = new( @"(gib|_lod\d|/lod|piece|_collision)", RegexOptions.Compiled );

	public static void Run( string label, List<string> mdls, List<ContentSource> sources, string projectRoot, Action<string> w, Options opt )
	{
		var scan = new ScanResult { Bsp = null!, Sources = sources };
		var assets = Path.Combine( projectRoot, "Assets" );
		var mats = new MaterialConverter( scan, assets, w ) { FlipNormalGreen = opt.FlipNormalGreen };
		var models = new ModelConverter( scan, assets, mats, w );

		var picked = new List<string>();
		int valve = 0, hidden = 0;
		foreach ( var m in mdls.Select( Paths.Norm ).Distinct().Order( StringComparer.Ordinal ) )
		{
			if ( Hidden.IsMatch( m ) ) { hidden++; continue; }
			if ( opt.Exclude.Any( x => m.StartsWith( Paths.Norm( x ) ) ) ) continue;
			var isValve = ValvePath.IsMatch( m ) || sources.Any( s => IsValve( s ) && s.Contains( m ) ); // also catches Valve models re-packed in a BSP or addon
			if ( isValve ) valve++;
			if ( opt.Valve == "skip" && isValve ) continue;
			if ( opt.Valve == "only" && !isValve ) continue;
			picked.Add( m );
		}
		w( $"{label}: {mdls.Count} models, {picked.Count} to convert ({valve} are Valve/GMod VPK content, valve={opt.Valve}; {hidden} gibs/LODs left out)" );

		var entries = new List<(string Folder, string Vmdl, string Title)>();
		var n = 0;
		foreach ( var m in picked )
		{
			n++;
			if ( n % 25 == 0 ) Console.Error.WriteLine( $"  {n}/{picked.Count} ..." );
			var vmdl = models.Get( m, physicsHull: true );
			if ( vmdl is null ) continue;
			if ( Rules( vmdl ) is null ) { w( $"  skipped (path has characters the gamemode refuses): {vmdl}" ); continue; }
			var folder = Path.GetDirectoryName( m )!.Replace( '\\', '/' );
			entries.Add( (folder, vmdl, Title( m )) );
		}

		foreach ( var p in mats.Problems.Concat( models.Problems ).Distinct() ) w( "  " + p );
		w( $"  {entries.Count} props written ({models.ModelsWritten} models, {mats.MaterialsWritten} materials, {mats.TexturesWritten} textures new this run)" );
		if ( entries.Count == 0 ) return;

		var id = Slug( opt.ListId ?? label );
		var name = opt.ListName ?? label;
		var dir = Path.Combine( assets, "content", "proplists" );
		Directory.CreateDirectory( dir );
		foreach ( var old in Directory.EnumerateFiles( dir, id + "*.proplist" ) ) File.Delete( old );

		if ( entries.Count <= opt.SplitOver )
		{
			WriteList( dir, id, name, "", opt.SortOrder, entries );
			w( $"  prop list: content/proplists/{id}.proplist ({entries.Count} props)" );
			return;
		}
		// one list per folder, named after what makes that folder different from the rest
		var groups = entries.GroupBy( e => e.Folder ).OrderBy( g => g.Key, StringComparer.Ordinal ).ToList();
		var common = CommonPrefix( groups.Select( g => g.Key ).ToList() );
		var merged = new Dictionary<string, List<(string Folder, string Vmdl, string Title)>>( StringComparer.Ordinal );
		foreach ( var g in groups )
		{
			var rest = g.Key.Length > common.Length ? g.Key[common.Length..].Trim( '/' ) : "";
			var key = rest.Length == 0 ? "misc" : string.Join( " ", rest.Split( '/' ).TakeLast( 2 ) );
			if ( !merged.TryGetValue( key, out var l ) ) merged[key] = l = [];
			l.AddRange( g );
		}
		// fold tiny folders into one "other" list so the menu doesn't get 50 tabs
		var small = merged.Where( kv => kv.Value.Count < 4 ).ToList();
		if ( small.Count > 1 )
		{
			var other = small.SelectMany( kv => kv.Value ).ToList();
			foreach ( var kv in small ) merged.Remove( kv.Key );
			merged["other"] = other;
		}
		var i = 0;
		foreach ( var (key, list) in merged.OrderBy( kv => kv.Key, StringComparer.Ordinal ) )
		{
			var subId = $"{id}_{Slug( key )}";
			WriteList( dir, subId, $"{name}: {Pretty( key )}", "", opt.SortOrder + i++, list );
			w( $"  prop list: content/proplists/{subId}.proplist ({list.Count} props)" );
		}
	}

	static void WriteList( string dir, string id, string name, string desc, int sort, List<(string Folder, string Vmdl, string Title)> list )
	{
		var props = new JsonArray();
		foreach ( var e in list.OrderBy( e => e.Title, StringComparer.OrdinalIgnoreCase ) )
			props.Add( new JsonObject { ["ModelPath"] = e.Vmdl, ["Title"] = e.Title } );
		var o = new JsonObject
		{
			["Id"] = id, ["DisplayName"] = name, ["Description"] = desc, ["SortOrder"] = sort, ["Props"] = props,
		};
		File.WriteAllText( Path.Combine( dir, id + ".proplist" ), o.ToJsonString( new JsonSerializerOptions { WriteIndented = true } ) );
	}

	/// <summary>the gamemode's BuildRules.NormalizeAssetPath: lowercase a-z 0-9 _ - . / only, at most 200 chars.</summary>
	static string? Rules( string vmdl )
	{
		var p = vmdl.Replace( '\\', '/' ).ToLowerInvariant();
		if ( p.Length > 200 || p.Contains( ".." ) || p.Contains( "//" ) ) return null;
		return p.All( c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.' or '/' ) ? p : null;
	}

	static string Title( string mdl )
	{
		var n = Path.GetFileNameWithoutExtension( mdl );
		n = Regex.Replace( n, @"[_\-]+", " " ).Trim();
		return n.Length == 0 ? mdl : char.ToUpperInvariant( n[0] ) + n[1..];
	}

	static string Pretty( string s ) => Title( s.Replace( ' ', '_' ) );
	static string Slug( string s ) => Regex.Replace( s.ToLowerInvariant(), @"[^a-z0-9]+", "_" ).Trim( '_' );

	static string CommonPrefix( List<string> paths )
	{
		if ( paths.Count == 0 ) return "";
		var parts = paths[0].Split( '/' ).ToList();
		foreach ( var p in paths.Skip( 1 ) )
		{
			var q = p.Split( '/' );
			var k = 0;
			while ( k < parts.Count && k < q.Length && parts[k] == q[k] ) k++;
			parts = parts.Take( k ).ToList();
		}
		return string.Join( "/", parts );
	}

	/// <summary>Every .mdl under a content folder's models/.</summary>
	public static List<string> FolderModels( FolderSource folder ) => folder.Names.Where( n => n.StartsWith( "models/" ) && n.EndsWith( ".mdl" ) ).ToList();

	/// <summary>Every .mdl a scanned map needs (static props and prop_* entities).</summary>
	public static List<string> MapModels( ScanResult r ) => r.Need.Keys.Where( k => k.EndsWith( ".mdl" ) ).ToList();
}
