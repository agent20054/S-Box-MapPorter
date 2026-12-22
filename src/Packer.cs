using System.IO.Hashing;
using System.Text;

namespace MapPorter;

static class Packer
{
	static readonly string[] ModelSiblings = [".vvd", ".dx90.vtx", ".dx80.vtx", ".sw.vtx", ".vtx", ".phy", ".ani"];

	public static void WriteGma( string outPath, string title, List<(string Name, byte[] Data)> files )
	{
		var crc = new Crc32();
		using ( var fs = File.Create( outPath ) )
		{
			void Put( byte[] b ) { fs.Write( b ); crc.Append( b ); }
			byte[] Z( string s ) => [.. Encoding.UTF8.GetBytes( s ), 0];
			Put( [.. "GMAD"u8, 3] );
			Put( BitConverter.GetBytes( 0UL ) );
			Put( BitConverter.GetBytes( (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() ) );
			Put( [0] ); // no required content
			Put( Z( title ) );
			Put( Z( "{\"description\":\"Packed by MapPorter for s&box's GMod mount\",\"type\":\"map\",\"tags\":[]}" ) );
			Put( Z( "MapPorter" ) );
			Put( BitConverter.GetBytes( 1 ) );
			for ( var i = 0; i < files.Count; i++ )
			{
				Put( BitConverter.GetBytes( (uint)(i + 1) ) );
				Put( Z( files[i].Name ) );
				Put( BitConverter.GetBytes( (long)files[i].Data.Length ) );
				Put( BitConverter.GetBytes( Crc32.HashToUInt32( files[i].Data ) ) );
			}
			Put( BitConverter.GetBytes( 0u ) );
			foreach ( var (_, data) in files ) Put( data );
			fs.Write( BitConverter.GetBytes( crc.GetCurrentHashAsUInt32() ) );
		}
	}

	public static void Pack( ScanResult r, string gmodRoot, Action<string> w, bool dryRun )
	{
		var bsp = r.Bsp;
		var hidden = r.Sources.Where( s => !s.VisibleToMount ).ToList();
		var take = new SortedSet<string>( r.Invisible, StringComparer.Ordinal );
		foreach ( var p in take.Where( p => p.EndsWith( ".mdl" ) ).ToList() )
			foreach ( var ext in ModelSiblings )
				if ( hidden.Any( s => s.Contains( p[..^4] + ext ) ) ) take.Add( p[..^4] + ext );
		foreach ( var extra in new[] { $"scripts/soundscapes_{bsp.Name}.txt", $"maps/{bsp.Name}.nav", $"maps/thumb/{bsp.Name}.png", $"maps/{bsp.Name}.png", $"maps/cfg/{bsp.Name}_particles.txt" } )
			if ( hidden.Any( s => s.Contains( extra ) ) ) take.Add( extra );

		var files = new List<(string, byte[])> { ($"maps/{bsp.Name}.bsp", File.ReadAllBytes( bsp.Path )) };
		foreach ( var p in take )
		{
			var data = hidden.Where( s => s.Contains( p ) ).Select( s => s.Read( p ) ).FirstOrDefault( d => d is not null );
			if ( data is null ) w( $"  could not read {p}" );
			else files.Add( (p, data) );
		}

		var outPath = Path.Combine( gmodRoot, "garrysmod", "addons", $"mapporter_{bsp.Name}.gma" );
		w( "" );
		w( $"Packing {files.Count} files ({files.Sum( f => (long)f.Item2.Length ) / 1e6:F1} MB) -> {outPath}" );
		if ( dryRun )
		{
			w( "(dry run: nothing written)" );
			return;
		}
		WriteGma( outPath, $"MapPorter: {bsp.Name}", files );
		w( "Done. Restart s&box (it lists mounted content at startup). The map is:" );
		w( $"  mount://gmod/maps/{bsp.Name}.bsp.scene" );
		if ( r.Missing.Count > 0 )
			w( $"Note: {r.Missing.Count} asset(s) are missing everywhere (listed above) and will show as errors in s&box too." );
	}
}
