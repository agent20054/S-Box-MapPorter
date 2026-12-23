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
bool dryRun = false, reindex = false, interactive = false, noFlip = false, colorCorrection = false;

for ( var i = 0; i < argsList.Count; i++ )
{
	var a = argsList[i];
	string Next() => i + 1 < argsList.Count ? argsList[++i] : throw new ArgumentException( $"{a} needs a value" );
	switch ( a.ToLowerInvariant() )
	{
		case "scan" or "pack" or "bake" or "props" when command is null && target is null: command = a.ToLowerInvariant(); break;
		case "--gmod": gmod = Next(); break;
		case "--project": project = Next(); break;
		case "--no-normal-flip": noFlip = true; break;
		case "--color-correction": colorCorrection = true; break;
		case "--content": content.Add( Next() ); break;
		case "--out": outFile = Next(); break;
		case "--sbox": sboxDir = Next(); break;
		case "--workshop": workshopDir = Next(); break;
		case "--no-workshop": noWorkshop = true; break;
		case "--cache": cacheDir = Next(); break;
		case "--lightmap-uvs": lmUvs = Next(); break;
		case "--map": mapFilter = Next(); break;
		case "--dry-run": dryRun = true; break;
		case "--valve": propOpt.Valve = Next().ToLowerInvariant(); break;
		case "--list-id": propOpt.ListId = Next(); break;
		case "--list-name": propOpt.ListName = Next(); break;
		case "--exclude": propOpt.Exclude.Add( Next() ); break;
		case "--sort": propOpt.SortOrder = int.Parse( Next() ); break;
		case "--reindex": reindex = true; break;
		case "-h" or "--help" or "/?":
			Console.WriteLine( Help );
			return 0;
		default: target = a; break;
	}
}

if ( args.Length == 2 && args[0] == "debug" ) { DebugTool.Run( args[1] ); return 0; }
Console.WriteLine( "MapPorter: Garry's Mod maps -> native s&box maps" );
Console.WriteLine();
if ( target is null )
{
	interactive = true;
	Console.Write( "Path to a .bsp, or an extracted map/addon folder (you can drag it in here): " );
	target = Console.ReadLine();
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
	Console.Write( "Choose 1 or 2: " );
	command = Console.ReadLine()?.Trim() == "2" ? "scan" : "bake";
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
	project ??= SboxInstall.ChooseProject( interactive );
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
return Pause( 0 );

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
		  --color-correction    apply the map's colour grading   --no-normal-flip     leave normal maps as they are
		  --lightmap-uvs <file> use this lightmap layout file    --dry-run            pack: show, don't write
		  props: --valve include|skip|only  --exclude <path>  --list-id <id>  --list-name <name>  --sort <number>

		README.md explains each one with examples.
		""";
}
