namespace MapPorter;
static class DebugTool
{
	public static void Run( string bspPath )
	{
		var gm = Environment.GetEnvironmentVariable( "MP_GMOD" );
		var extra = gm is null ? new List<ContentSource>() : GmodInstall.Sources( gm, false, Path.Combine( AppContext.BaseDirectory, "gmod_index_cache.json" ) );
		var r = Scanner.Scan( bspPath, extra );
		foreach ( var p in (Environment.GetEnvironmentVariable( "MP_FILES" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var d = r.Read( p );
			Console.WriteLine( $"== {p} ({r.Find( p )?.Label})" );
			if ( d is null ) continue;
			var dump = Environment.GetEnvironmentVariable( "MP_DUMP" );
			if ( dump is not null ) { File.WriteAllBytes( Path.Combine( dump, Path.GetFileName( p ) ), d ); continue; }
			if ( p.EndsWith( ".vtf" ) ) { var img = Vtf.Decode( d ); var hist = new int[8]; for ( var i = 3; i < img.Rgba.Length; i += 4 ) hist[img.Rgba[i] / 32]++; Console.WriteLine( $"{img.Width}x{img.Height} alpha={img.HasAlpha} hist={string.Join( ",", hist )}" ); }
			else Console.WriteLine( System.Text.Encoding.UTF8.GetString( d ) );
		}
	}
}
