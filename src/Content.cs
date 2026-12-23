using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>Somewhere assets can be found. VisibleToMount: does s&box's GMod mount already see it?</summary>
abstract class ContentSource( string label, bool visibleToMount )
{
	public string Label { get; } = label;
	public bool VisibleToMount { get; } = visibleToMount;
	public abstract bool Contains( string path );
	public abstract byte[]? Read( string path );
	public abstract IEnumerable<string> Names { get; }
}

/// <summary>Loose files under a folder, keyed by lowercase game path.</summary>
sealed class FolderSource : ContentSource
{
	readonly Dictionary<string, string> files;
	public FolderSource( string label, bool visible, Dictionary<string, string> files ) : base( label, visible ) => this.files = files;

	public static readonly string[] AssetDirs = ["materials", "models", "sound", "maps", "particles", "resource", "scripts"];

	public static FolderSource FromRoot( string label, string root, bool visible )
	{
		var files = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var sub in Directory.Exists( root ) ? Directory.EnumerateDirectories( root ) : [] )
		{
			if ( !AssetDirs.Contains( System.IO.Path.GetFileName( sub ).ToLowerInvariant() ) ) continue;
			foreach ( var f in SafeEnumerate( sub ) )
				files.TryAdd( Paths.Norm( System.IO.Path.GetRelativePath( root, f ) ), f );
		}
		return new FolderSource( label, visible, files );
	}

	public static IEnumerable<string> SafeEnumerate( string dir )
	{
		var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
		return Directory.EnumerateFiles( dir, "*", options );
	}

	public override bool Contains( string path ) => files.ContainsKey( path );
	public override byte[]? Read( string path ) => files.TryGetValue( path, out var f ) ? File.ReadAllBytes( f ) : null;
	public override IEnumerable<string> Names => files.Keys;
}

sealed class PakSource : ContentSource
{
	readonly ZipArchive? zip;
	readonly Dictionary<string, ZipArchiveEntry> entries = new( StringComparer.Ordinal );

	public PakSource( Bsp bsp ) : base( "packed in the BSP", true )
	{
		zip = bsp.Pak();
		if ( zip is null ) return;
		foreach ( var e in zip.Entries )
			entries.TryAdd( Paths.Norm( e.FullName ), e );
	}

	public override bool Contains( string path ) => entries.ContainsKey( path );
	public override byte[]? Read( string path )
	{
		if ( !entries.TryGetValue( path, out var e ) ) return null;
		using var s = e.Open();
		using var m = new MemoryStream();
		s.CopyTo( m );
		return m.ToArray();
	}
	public override IEnumerable<string> Names => entries.Keys;
}

sealed class VpkSource : ContentSource
{
	readonly string path;
	readonly long dataBase;
	readonly Dictionary<string, (byte[] Preload, ushort Archive, uint Offset, uint Length)> entries = new( StringComparer.Ordinal );

	public VpkSource( string label, string path, bool visible ) : base( label, visible )
	{
		this.path = path;
		using var fs = File.OpenRead( path );
		var r = new BinaryReader( fs );
		if ( r.ReadUInt32() != 0x55AA1234 ) return;
		var version = r.ReadUInt32();
		var treeSize = r.ReadUInt32();
		var header = version == 1 ? 12 : 28;
		dataBase = header + treeSize;
		fs.Position = header;
		var tree = r.ReadBytes( (int)treeSize );
		var pos = 0;
		string CStr()
		{
			var end = Array.IndexOf( tree, (byte)0, pos );
			var s = Encoding.UTF8.GetString( tree, pos, end - pos );
			pos = end + 1;
			return s;
		}
		while ( pos < tree.Length )
		{
			var ext = CStr();
			if ( ext.Length == 0 ) break;
			while ( true )
			{
				var dir = CStr();
				if ( dir.Length == 0 ) break;
				while ( true )
				{
					var name = CStr();
					if ( name.Length == 0 ) break;
					var preloadLen = BitConverter.ToUInt16( tree, pos + 4 );
					var archive = BitConverter.ToUInt16( tree, pos + 6 );
					var offset = BitConverter.ToUInt32( tree, pos + 8 );
					var length = BitConverter.ToUInt32( tree, pos + 12 );
					pos += 18;
					var preload = tree[pos..(pos + preloadLen)];
					pos += preloadLen;
					var full = (dir.Trim().Length == 0 ? name : $"{dir}/{name}") + (ext.Trim().Length == 0 ? "" : $".{ext}");
					entries.TryAdd( Paths.Norm( full ), (preload, archive, offset, length) );
				}
			}
		}
	}

	public override bool Contains( string p ) => entries.ContainsKey( p );
	public override byte[]? Read( string p )
	{
		if ( !entries.TryGetValue( p, out var e ) ) return null;
		if ( e.Length == 0 ) return e.Preload;
		var file = e.Archive == 0x7FFF ? path : path[..^"_dir.vpk".Length] + $"_{e.Archive:000}.vpk";
		long offset = e.Archive == 0x7FFF ? dataBase + e.Offset : e.Offset;
		try
		{
			using var fs = File.OpenRead( file );
			fs.Position = offset;
			var data = new byte[e.Length];
			fs.ReadExactly( data );
			return [.. e.Preload, .. data];
		}
		catch ( IOException ) { return null; }
	}
	public override IEnumerable<string> Names => entries.Keys;
}

sealed class GmaSource : ContentSource
{
	readonly string path;
	readonly long dataStart;
	readonly Dictionary<string, (long Offset, long Size)> entries = new( StringComparer.Ordinal );

	public GmaSource( string label, string path, bool mounted = true ) : base( label, mounted )
	{
		this.path = path;
		using var fs = new BufferedStream( File.OpenRead( path ), 1 << 16 );
		var r = new BinaryReader( fs );
		if ( r.ReadUInt32() != 0x44414d47 ) return;
		var version = r.ReadByte();
		r.ReadUInt64(); r.ReadUInt64();
		if ( version > 1 ) while ( CStr( r ).Length > 0 ) { }
		CStr( r ); CStr( r ); CStr( r );
		r.ReadInt32();
		long offset = 0;
		while ( r.ReadUInt32() != 0 )
		{
			var name = Paths.Norm( CStr( r ) );
			var size = r.ReadInt64();
			r.ReadUInt32();
			entries.TryAdd( name, (offset, size) );
			offset += size;
		}
		dataStart = fs.Position;
	}

	static string CStr( BinaryReader r )
	{
		var bytes = new List<byte>();
		byte b;
		while ( (b = r.ReadByte()) != 0 ) bytes.Add( b );
		return Encoding.UTF8.GetString( bytes.ToArray() );
	}

	public override bool Contains( string p ) => entries.ContainsKey( p );
	public override byte[]? Read( string p )
	{
		if ( !entries.TryGetValue( p, out var e ) || e.Size > 256 << 20 ) return null;
		using var fs = File.OpenRead( path );
		fs.Position = dataStart + e.Offset;
		var data = new byte[e.Size];
		fs.ReadExactly( data );
		return data;
	}
	public override IEnumerable<string> Names => entries.Keys;
}

static class GmodInstall
{
	public const string LooseLabel = "GMod loose files";
	static readonly string[] LooseExts = [".vmt", ".vtf", ".mdl", ".vvd", ".vtx", ".phy", ".ani", ".wav", ".mp3", ".ogg", ".bsp", ".pcf", ".txt"];
	static readonly Regex SkipLoose = new( @"^(addons|download|cache|data|downloadlists|saves|dupes|lua|gamemodes)(/|$)" );

	public static string? Find()
	{
		var candidates = SteamLibraries.Common().Select( c => System.IO.Path.Combine( c, "GarrysMod" ) );
		return candidates.FirstOrDefault( c => File.Exists( System.IO.Path.Combine( c, "garrysmod", "garrysmod_dir.vpk" ) ) );
	}

	

	/// <summary>
	/// Mirrors s&box's GMod mount (sbox-mounts, SourceEngine/Code/Mounts/Source/Files.cs ScanContent): each top-level
	/// folder of the install is a root for loose files, and every .vpk/.gma anywhere in the install is an archive.
	/// </summary>
	public static List<ContentSource> Sources( string root, bool reindex, string cacheFile )
	{
		root = System.IO.Path.GetFullPath( root );
		GmodCache? cache = null;
		if ( !reindex && File.Exists( cacheFile ) )
		{
			try { cache = JsonSerializer.Deserialize( File.ReadAllText( cacheFile ), CacheJson.Default.GmodCache ); } catch { }
			if ( cache?.Root != root ) cache = null;
			else Console.Error.WriteLine( "  (using the saved list of GMod files; use --reindex after adding or removing GMod content)" );
		}
		if ( cache is null )
		{
			Console.Error.WriteLine( "  Listing GMod files (first run only, can take a minute) ..." );
			var archives = new List<string>();
			var loose = new Dictionary<string, string>( StringComparer.Ordinal );
			foreach ( var top in Directory.EnumerateDirectories( root ).Order( StringComparer.OrdinalIgnoreCase ) )
			{
				var topName = System.IO.Path.GetFileName( top ).ToLowerInvariant();
				var prefix = topName is "materials" or "models" or "sound" or "scripts" or "maps" ? topName + "/" : "";
				foreach ( var f in FolderSource.SafeEnumerate( top ) )
				{
					var lower = f.ToLowerInvariant();
					if ( lower.EndsWith( ".gma" ) || lower.EndsWith( ".vpk" ) ) { archives.Add( f ); continue; }
					if ( !LooseExts.Any( lower.EndsWith ) ) continue;
					var rel = Paths.Norm( System.IO.Path.GetRelativePath( top, f ) );
					if ( topName == "garrysmod" && SkipLoose.IsMatch( rel ) ) continue;
					loose.TryAdd( prefix + rel, f );
				}
			}
			cache = new GmodCache( root, archives, loose );
			try { File.WriteAllText( cacheFile, JsonSerializer.Serialize( cache, CacheJson.Default.GmodCache ) ); } catch ( IOException ) { }
		}

		var sources = new List<ContentSource>();
		var ordered = cache.Archives.OrderBy( a => !Rel( root, a ).StartsWith( "garrysmod/" ) )
			.ThenBy( a => !a.EndsWith( ".gma", StringComparison.OrdinalIgnoreCase ) )
			.ThenBy( a => a, StringComparer.OrdinalIgnoreCase );
		foreach ( var a in ordered )
		{
			if ( !File.Exists( a ) ) continue;
			// our own output: ignore it so re-packing a map always starts from the real sources
			if ( System.IO.Path.GetFileName( a ).StartsWith( "mapporter_", StringComparison.OrdinalIgnoreCase ) ) continue;
			var lower = a.ToLowerInvariant();
			try
			{
				if ( lower.EndsWith( ".gma" ) ) sources.Add( new GmaSource( "GMod " + Rel( root, a ), a ) );
				else if ( lower.EndsWith( "_dir.vpk" ) || !Regex.IsMatch( lower, @"_\d{3}\.vpk$" ) )
					sources.Add( new VpkSource( "GMod " + Rel( root, a ), a, true ) );
			}
			catch ( Exception e ) when ( e is IOException or EndOfStreamException or ArgumentException )
			{
				Console.Error.WriteLine( $"  warning: could not read {a}: {e.Message}" );
			}
		}
		sources.Add( new FolderSource( LooseLabel, true, cache.Loose ) );
		return sources;
	}

	static string Rel( string root, string p ) => Paths.Norm( System.IO.Path.GetRelativePath( root, p ) );
}

public sealed record GmodCache( string Root, List<string> Archives, Dictionary<string, string> Loose );

[System.Text.Json.Serialization.JsonSerializable( typeof( GmodCache ) )]
[System.Text.Json.Serialization.JsonSerializable( typeof( float ) )]
[System.Text.Json.Serialization.JsonSerializable( typeof( int ) )]
[System.Text.Json.Serialization.JsonSerializable( typeof( bool ) )]
[System.Text.Json.Serialization.JsonSerializable( typeof( string ) )]
[System.Text.Json.Serialization.JsonSerializable( typeof( long ) )]
internal partial class CacheJson : System.Text.Json.Serialization.JsonSerializerContext { }

/// <summary>Garry's Mod workshop downloads (steamapps/workshop/content/4000): each subscribed addon is a .gma, or an
/// older LZMA-packed "_legacy.bin" that is unpacked once into a cache folder. s&box's GMod mount never sees these.</summary>
static class WorkshopContent
{
	/// <summary>The workshop folder that belongs to a GMod install, if there is one.</summary>
	public static string? FindFor( string gmodRoot )
	{
		var steamapps = System.IO.Path.GetDirectoryName( System.IO.Path.GetDirectoryName( System.IO.Path.GetFullPath( gmodRoot ).TrimEnd( '/', '\\' ) ) );
		if ( steamapps is null ) return null;
		var dir = System.IO.Path.Combine( steamapps, "workshop", "content", "4000" );
		return Directory.Exists( dir ) ? dir : null;
	}

	public static List<ContentSource> Sources( string dir, string cacheDir )
	{
		var sources = new List<ContentSource>();
		Directory.CreateDirectory( cacheDir );
		foreach ( var item in Directory.EnumerateDirectories( dir ).Order( StringComparer.Ordinal ) )
		{
			var id = System.IO.Path.GetFileName( item );
			foreach ( var f in Directory.EnumerateFiles( item ) )
			{
				var lower = f.ToLowerInvariant();
				string? gma = null;
				try
				{
					if ( lower.EndsWith( ".gma" ) ) gma = f;
					else if ( lower.EndsWith( ".bin" ) )
					{
						gma = System.IO.Path.Combine( cacheDir, id + ".gma" );
						if ( !File.Exists( gma ) || File.GetLastWriteTimeUtc( gma ) < File.GetLastWriteTimeUtc( f ) )
						{
							Console.Error.WriteLine( $"  unpacking workshop addon {id} ..." );
							Unlzma( f, gma );
						}
					}
					if ( gma is not null ) sources.Add( new GmaSource( $"workshop addon {id}", gma, false ) );
				}
				catch ( Exception e ) when ( e is IOException or EndOfStreamException or ArgumentException or InvalidDataException or UnauthorizedAccessException )
				{
					Console.Error.WriteLine( $"  warning: could not read workshop addon {id}: {e.Message}" );
				}
			}
		}
		return sources;
	}

	/// <summary>LZMA "alone" format: 5 bytes of coder properties, the unpacked size (8 bytes), then the stream.</summary>
	static void Unlzma( string src, string dst )
	{
		using var input = File.OpenRead( src );
		var props = new byte[5];
		if ( input.Read( props, 0, 5 ) != 5 ) throw new InvalidDataException( "too short" );
		var sizeBytes = new byte[8];
		if ( input.Read( sizeBytes, 0, 8 ) != 8 ) throw new InvalidDataException( "too short" );
		var size = BitConverter.ToInt64( sizeBytes, 0 );
		var tmp = dst + ".part";
		using ( var output = File.Create( tmp ) )
		{
			var decoder = new SevenZip.Compression.LZMA.Decoder();
			decoder.SetDecoderProperties( props );
			decoder.Code( input, output, input.Length - 13, size, null );
		}
		File.Move( tmp, dst, true );
	}
}

/// <summary>Where Steam keeps its games on this PC.</summary>
static class SteamLibraries
{
	/// <summary>Every steamapps/common folder: Steam's own list of libraries, then the usual places on each drive.</summary>
	public static IEnumerable<string> Common()
	{
		var roots = new List<string>
		{
			System.IO.Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ProgramFilesX86 ), "Steam" ),
			System.IO.Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), ".steam", "steam" ),
		};
		foreach ( var drive in DriveInfo.GetDrives().Where( d => d.IsReady ) )
			foreach ( var name in new[] { "SteamLibrary", "Steam" } )
				roots.Add( System.IO.Path.Combine( drive.RootDirectory.FullName, name ) );
		foreach ( var root in roots.ToList() )
		{
			var list = System.IO.Path.Combine( root, "steamapps", "libraryfolders.vdf" );
			try
			{
				if ( File.Exists( list ) )
					foreach ( Match m in Regex.Matches( File.ReadAllText( list ), "\"path\"\\s+\"([^\"]+)\"" ) )
						roots.Add( m.Groups[1].Value.Replace( "\\\\", "\\" ) );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}
		return roots.Select( r => System.IO.Path.Combine( r, "steamapps", "common" ) ).Distinct( StringComparer.OrdinalIgnoreCase ).Where( Directory.Exists );
	}
}

/// <summary>The s&box install and the projects made with it.</summary>
static class SboxInstall
{
	public static string? Find( string? gmodRoot )
	{
		var commons = SteamLibraries.Common().ToList();
		// most people have both games in the same library
		if ( gmodRoot is not null && System.IO.Path.GetDirectoryName( System.IO.Path.GetFullPath( gmodRoot ).TrimEnd( '/', '\\' ) ) is { } beside ) commons.Insert( 0, beside );
		return commons.Select( c => System.IO.Path.Combine( c, "sbox" ) ).FirstOrDefault( c => File.Exists( System.IO.Path.Combine( c, "sbox-dev.exe" ) ) );
	}

	/// <summary>The project to write to when none was given: the last one used, or one picked from Documents/s&box projects.</summary>
	public static string? ChooseProject( Func<string, string>? ask, string options )
	{
		var memory = System.IO.Path.Combine( AppContext.BaseDirectory, "last_project.txt" );
		var last = File.Exists( memory ) ? File.ReadAllText( memory ).Trim() : "";
		if ( !Directory.Exists( last ) ) last = "";
		var home = System.IO.Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ), "s&box projects" );
		var found = Directory.Exists( home )
			? Directory.EnumerateDirectories( home ).Where( d => Directory.EnumerateFiles( d, "*.sbproj" ).Any() ).Order( StringComparer.OrdinalIgnoreCase ).ToList() : [];
		if ( ask is null ) return last.Length > 0 ? last : found.Count == 1 ? found[0] : null;

		Console.WriteLine( "Which s&box project should the map go into?" );
		for ( var i = 0; i < found.Count; i++ ) Console.WriteLine( $"  {i + 1,3}. {System.IO.Path.GetFileName( found[i] )}" );
		Console.WriteLine( (found.Count > 0 ? "A number, or the path" : "Path") + " of the project's folder" + (last.Length > 0 ? $" (Enter for {System.IO.Path.GetFileName( last )})" : "") );
		var answer = ask( options.Length > 0 ? $"  {options}: " : "  : " ).Trim().Trim( '"' );
		var project = answer.Length == 0 ? last : int.TryParse( answer, out var pick ) && pick >= 1 && pick <= found.Count ? found[pick - 1] : answer;
		if ( project.Length == 0 ) return null;
		try { if ( Directory.Exists( project ) ) File.WriteAllText( memory, project ); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		return project;
	}
}
