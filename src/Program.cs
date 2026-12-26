using System.Text.RegularExpressions;
using MapPorter;

// MapPorter: turns Garry's Mod maps into native s&box maps.
//   MapPorter.exe                          interactive: paste or drag a path, pick convert or scan
//   MapPorter.exe <bsp|folder>             same, with the path given (drag & drop onto the exe)
//   MapPorter.exe bake|scan|props|pack <bsp|folder> [options]     README.md explains every option

var argsList = args.ToList();
string? command = null, target = null, gmod = null, outFile = null, mapFilter = null, project = null, sboxDir = null, lmUvs = null, workshopDir = null, cacheDir = null;
var noWorkshop = false;
var propOpt = new PropPack.Options();
var content = new List<string>();
bool dryRun = false, reindex = false, interactive = false, noFlip = false, colorCorrection = true;

if ( args.Length == 2 && args[0] == "debug" ) { DebugTool.Run( args[1] ); return 0; }
for ( var i = 0; i < argsList.Count; i++ )
{
	var a = argsList[i];
	if ( a.ToLowerInvariant() is "-h" or "--help" or "/?" ) { Console.WriteLine( Help ); return 0; }
	if ( a.ToLowerInvariant() is "scan" or "pack" or "bake" or "props" && command is null && target is null ) { command = a.ToLowerInvariant(); continue; }
	if ( !a.StartsWith( "--" ) ) { target = a; continue; }
	var value = TakesValue( a ) && i + 1 < argsList.Count ? argsList[++i] : null;
	if ( SetOption( a, value ) is { } problem ) { Console.WriteLine( $"{problem} See --help." ); return 1; }
}

Console.WriteLine( "MapPorter: Garry's Mod maps -> native s&box maps" );
Console.WriteLine();
const string ContentOptions = "[--content <folder>] [--map <text>]";
var asked = target is null;
if ( target is null )
{
	interactive = true;
	Console.WriteLine( "Path to a .bsp, or an extracted map/addon folder (you can drag it in here)" );
	target = Ask( $"  {ContentOptions}: " );
}
target = target?.Trim().Trim( '"' );
if ( string.IsNullOrEmpty( target ) || !(File.Exists( target ) || Directory.Exists( target )) )
{
	Console.WriteLine( $"Not found: {target}" );
	return Pause( 1 );
}
if ( command is null )
{
	interactive = true;
	Console.WriteLine( "  1 = Convert to a native s&box map (scene, materials, textures)" );
	Console.WriteLine( "  2 = Scan only (report what the map needs)" );
	Console.WriteLine( "  3 = Convert only the models, as s&box props [--valve include|skip|only] [--exclude <path>] [--list-id <id>] [--list-name <name>] [--sort <number>]" );
	Console.WriteLine( "  4 = Pack into a .gma for s&box's Garry's Mod mount [--dry-run]" );
	Console.WriteLine( "Choose 1, 2, 3 or 4" );
	while ( command is null )
	{
		var choice = Ask( $"  {(asked ? "" : ContentOptions + " ")}[--reindex] [--no-workshop] [--workshop <folder>] [--gmod <folder>] [--cache <folder>] [--out <file>]: " );
		command = choice switch { "" or "1" => "bake", "2" => "scan", "3" => "props", "4" => "pack", _ => null };
		if ( command is null ) Console.WriteLine( $"\"{choice}\" isn't one of the choices." );
	}
}

gmod ??= GmodInstall.Find();
if ( gmod is null )
{
	if ( command == "pack" ) { Console.WriteLine( "Couldn't find Garry's Mod. Pass --gmod \"<path to GarrysMod>\"." ); return Pause( 1 ); }
	Console.WriteLine( "Couldn't find Garry's Mod: the report won't know what GMod already has." );
}
else Console.WriteLine( $"Garry's Mod: {gmod}" );

if ( command is "bake" or "props" )
{
	project ??= SboxInstall.ChooseProject( interactive ? Ask : null, command == "bake" ? "[--no-color-correction] [--no-normal-flip] [--sbox <folder>] [--lightmap-uvs <file>]" : "" );
	if ( project is null ) { Console.WriteLine( "Which s&box project? Pass --project \"<folder with the .sbproj>\"." ); return Pause( 1 ); }
	if ( !Directory.Exists( project ) ) { Console.WriteLine( $"s&box project not found: {project}. Pass --project \"<folder with the .sbproj>\"." ); return Pause( 1 ); }
	Console.WriteLine( $"s&box project: {project}" );
}
if ( command == "bake" )
{
	// s&box's data folder holds the lightmap layout it saved when the map was first opened
	sboxDir ??= SboxInstall.Find( gmod );
	Console.WriteLine( sboxDir is null ? "Couldn't find s&box: pass --sbox \"<s&box folder>\", or the lighting stays patchy." : $"s&box: {sboxDir}" );
}

var lines = new List<string>();
void W( string s ) { Console.WriteLine( s ); lines.Add( s ); }

var propFolderMode = command == "props" && Directory.Exists( target ) && !FolderSource.SafeEnumerate( target ).Any( f => f.EndsWith( ".bsp", StringComparison.OrdinalIgnoreCase ) );
var bsps = propFolderMode ? [] : File.Exists( target ) ? [target]
	: FolderSource.SafeEnumerate( target ).Where( f => f.EndsWith( ".bsp", StringComparison.OrdinalIgnoreCase ) ).Order().ToList();
if ( mapFilter is not null ) bsps = bsps.Where( b => Path.GetFileName( b ).Contains( mapFilter, StringComparison.OrdinalIgnoreCase ) ).ToList();
if ( bsps.Count == 0 && !propFolderMode ) { Console.WriteLine( "No .bsp found." ); return Pause( 1 ); }
if ( bsps.Count > 1 && interactive )
{
	Console.WriteLine( $"{bsps.Count} maps found:" );
	for ( var i = 0; i < bsps.Count; i++ ) Console.WriteLine( $"  {i + 1,3}. {Path.GetFileNameWithoutExtension( bsps[i] )}" );
	Console.Write( "Which one? (number, or Enter for all): " );
	if ( int.TryParse( Console.ReadLine(), out var pick ) && pick >= 1 && pick <= bsps.Count ) bsps = [bsps[pick - 1]];
}

var shared = new List<ContentSource>();
foreach ( var c in content )
{
	Console.Error.WriteLine( $"Listing {c} ..." );
	shared.Add( FolderSource.FromRoot( $"folder {c}", c, false ) );
}
if ( gmod is not null )
{
	Console.Error.WriteLine( "Reading Garry's Mod content ..." );
	var cacheFile = Path.Combine( AppContext.BaseDirectory, "gmod_index_cache.json" );
	shared.AddRange( GmodInstall.Sources( gmod, reindex, cacheFile ) );
	workshopDir ??= WorkshopContent.FindFor( gmod );
}
if ( workshopDir is not null && !noWorkshop && Directory.Exists( workshopDir ) )
{
	// the addons you're subscribed to: a map's required packs (props, textures) come from here
	Console.Error.WriteLine( $"Reading workshop addons in {workshopDir} ..." );
	var ws = WorkshopContent.Sources( workshopDir, cacheDir ?? Path.Combine( AppContext.BaseDirectory, "workshop_cache" ) );
	Console.Error.WriteLine( $"  {ws.Count} workshop addons" );
	shared.AddRange( ws );
}
// GMod mounts addons in front of what lies loose in its own folder, so an old copy left there doesn't count
foreach ( var loose in shared.Where( s => s.Label == GmodInstall.LooseLabel ).ToList() ) { shared.Remove( loose ); shared.Add( loose ); }

if ( propFolderMode )
{
	Console.Error.WriteLine( $"Listing {target} ..." );
	var own = FolderSource.FromRoot( "the content folder", target, false );
	var name = Path.GetFileName( Path.GetFullPath( target ).TrimEnd( '/', '\\' ) );
	PropPack.Run( name, PropPack.FolderModels( own ), [own, .. shared], project!, W, propOpt );
}

var folders = new Dictionary<string, FolderSource>( StringComparer.OrdinalIgnoreCase );
var failed = false;
foreach ( var b in bsps )
{
	// <root>/maps/x.bsp -> <root>
	var dir = Path.GetDirectoryName( Path.GetFullPath( b ) )!;
	var root = Path.GetFileName( dir ).Equals( "maps", StringComparison.OrdinalIgnoreCase ) ? Path.GetDirectoryName( dir )! : dir;
	if ( !folders.TryGetValue( root, out var folder ) )
	{
		Console.Error.WriteLine( $"Listing {root} ..." );
		folders[root] = folder = FolderSource.FromRoot( "the map's folder", root, false );
	}
	try
	{
		var result = Scanner.Scan( b, [folder, .. shared] );
		Scanner.Report( result, W );
		if ( command == "pack" ) Packer.Pack( result, gmod!, W, dryRun );
		if ( command == "props" ) PropPack.Run( "Map props " + Path.GetFileNameWithoutExtension( b ), PropPack.MapModels( result ), result.Sources, project!, W, propOpt );
		if ( command == "bake" ) Baker.Bake( result, project!, W, new Baker.Options { FlipNormalGreen = !noFlip, SboxDir = sboxDir, LightmapUvs = lmUvs, ColorCorrection = colorCorrection } );
	}
	catch ( Exception e ) when ( e is IOException or InvalidDataException or UnauthorizedAccessException )
	{
		W( $"{Path.GetFileName( b )}: {e.Message}" );
		failed = true;
	}
	W( "" );
	W( new string( '-', 78 ) );
}

outFile ??= interactive ? Path.Combine( AppContext.BaseDirectory, "last_report.txt" ) : null;
if ( outFile is not null )
{
	File.WriteAllLines( outFile, lines );
	Console.WriteLine( $"Report saved to {outFile}" );
}
return Pause( failed ? 1 : 0 );

// Reads an answer in the window. Options can follow it, as on the command line: 1 --reindex --out report.txt
string Ask( string prompt )
{
	while ( true )
	{
		Console.Write( prompt );
		var line = (Console.ReadLine() ?? "").Trim();
		var (answer, options) = SplitAnswer( line );
		string? problem = null;
		foreach ( var (name, value) in options )
		{
			if ( name.Equals( "--help", StringComparison.OrdinalIgnoreCase ) ) { problem = Help; break; }
			problem = SetOption( name, value );
			if ( problem is not null ) break;
		}
		if ( problem is null ) return answer;
		Console.WriteLine( problem );
	}
}

static (string Answer, List<(string Name, string? Value)> Options) SplitAnswer( string line )
{
	var options = new List<(string, string?)>();
	// a path may hold " --" itself
	if ( File.Exists( line ) || Directory.Exists( line ) ) return (line, options);
	var answer = Regex.Match( line, @"^(?:""(?<a>[^""]*)""|(?<a>(?!--).*?))(?=\s+--|\s*$)" );
	var rest = line[answer.Length..];
	// a value runs to the next option, so a folder with spaces works without quotes too
	foreach ( Match m in Regex.Matches( rest, @"(?<=^|\s)(?<n>--[A-Za-z-]+)(?:\s+(?:""(?<v>[^""]*)""|(?<v>(?!--).+?)))?(?=\s+--|\s*$)" ) )
		options.Add( (m.Groups["n"].Value, m.Groups["v"].Success ? m.Groups["v"].Value : null) );
	return (answer.Groups["a"].Value.Trim(), options);
}

static bool TakesValue( string option ) => option.ToLowerInvariant() is "--gmod" or "--project" or "--content" or "--out" or "--sbox" or "--workshop" or "--cache"
	or "--lightmap-uvs" or "--map" or "--valve" or "--list-id" or "--list-name" or "--exclude" or "--sort";

// Sets one option, or says what is wrong with it.
string? SetOption( string option, string? value )
{
	if ( TakesValue( option ) && string.IsNullOrWhiteSpace( value ) ) return $"{option} needs a value.";
	if ( !TakesValue( option ) && value is not null ) return $"{option} doesn't take a value (\"{value}\").";
	switch ( option.ToLowerInvariant() )
	{
		case "--gmod": gmod = value; break;
		case "--project": project = value; break;
		case "--no-normal-flip": noFlip = true; break;
		case "--no-color-correction": colorCorrection = false; break;
		case "--color-correction": break; // on by itself now
		case "--content": content.Add( value! ); break;
		case "--out": outFile = value; break;
		case "--sbox": sboxDir = value; break;
		case "--workshop": workshopDir = value; break;
		case "--no-workshop": noWorkshop = true; break;
		case "--cache": cacheDir = value; break;
		case "--lightmap-uvs": lmUvs = value; break;
		case "--map": mapFilter = value; break;
		case "--dry-run": dryRun = true; break;
		case "--valve":
			if ( value!.ToLowerInvariant() is not ("include" or "skip" or "only") ) return "--valve takes include, skip or only.";
			propOpt.Valve = value.ToLowerInvariant();
			break;
		case "--list-id": propOpt.ListId = value; break;
		case "--list-name": propOpt.ListName = value; break;
		case "--exclude": propOpt.Exclude.Add( value! ); break;
		case "--sort":
			if ( !int.TryParse( value, out var sort ) ) return "--sort takes a number.";
			propOpt.SortOrder = sort;
			break;
		case "--reindex": reindex = true; break;
		default: return $"There is no option {option}.";
	}
	return null;
}

int Pause( int code )
{
	if ( interactive )
	{
		Console.WriteLine( "Press Enter to close." );
		Console.ReadLine();
	}
	return code;
}

partial class Program
{
	const string Help = """
		MapPorter bake|scan|props|pack <map.bsp or folder> [options]

		  bake    convert to a native s&box map      scan   list what the map needs and what is missing
		  props   turn models into s&box props       pack   pack the map into a .gma for s&box's GMod mount

		  --project <folder>    s&box project to write to        --gmod <folder>      Garry's Mod install
		  --sbox <folder>       s&box install                    --workshop <folder>  workshop addons (content/4000)
		  --no-workshop         ignore workshop addons           --content <folder>   extra GMod content (repeatable)
		  --cache <folder>      where addons are unpacked        --map <text>         only maps with this in their name
		  --reindex             re-read Garry's Mod's files      --out <file>         save the report
		  --no-color-correction leave out the map's colour grading   --no-normal-flip     leave normal maps as they are
		  --lightmap-uvs <file> use this lightmap layout file    --dry-run            pack: show, don't write
		  props: --valve include|skip|only  --exclude <path>  --list-id <id>  --list-name <name>  --sort <number>

		README.md explains each one with examples.
		""";
}
