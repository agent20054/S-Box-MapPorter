using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>A Source 1 BSP (VBSP v19-21, GMod's own maps included). Only what asset discovery needs.</summary>
sealed class Bsp
{
	public const int LumpEntities = 0, LumpGameLump = 35, LumpPakfile = 40, LumpTexdataStrings = 43;

	public string Path { get; }
	public string Name { get; }
	public int Version { get; }
	public long Size { get; }
	readonly (int Offset, int Length)[] lumps = new (int, int)[64];
	readonly int[] lumpVersions = new int[64];
	public int LumpVersion( int index ) => lumpVersions[index];
	readonly FileStream file;

	public Bsp( string path )
	{
		Path = path;
		Name = System.IO.Path.GetFileNameWithoutExtension( path ).ToLowerInvariant();
		file = File.OpenRead( path );
		Size = file.Length;
		var header = new byte[8 + 64 * 16];
		file.ReadExactly( header );
		if ( Encoding.ASCII.GetString( header, 0, 4 ) != "VBSP" )
			throw new InvalidDataException( $"{path} is not a Source 1 BSP." );
		Version = BitConverter.ToInt32( header, 4 );
		for ( var i = 0; i < 64; i++ )
		{
			lumps[i] = (BitConverter.ToInt32( header, 8 + i * 16 ), BitConverter.ToInt32( header, 12 + i * 16 ));
			lumpVersions[i] = BitConverter.ToInt32( header, 16 + i * 16 );
		}
	}

	byte[] ReadRange( long offset, int length )
	{
		var data = new byte[Math.Max( 0, length )];
		file.Position = offset;
		file.ReadExactly( data );
		return data;
	}

	public byte[] Lump( int index, bool decompress = true )
	{
		var (offset, length) = lumps[index];
		var raw = ReadRange( offset, length );
		return decompress ? Lzma.DecompressSourceLump( raw ) : raw;
	}

	public List<Dictionary<string, List<string>>> Entities()
	{
		var text = Encoding.UTF8.GetString( Lump( LumpEntities ) ).TrimEnd( '\0' );
		var list = new List<Dictionary<string, List<string>>>();
		foreach ( Match block in Regex.Matches( text, @"\{(.*?)\}", RegexOptions.Singleline ) )
		{
			var ent = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
			foreach ( Match kv in Regex.Matches( block.Groups[1].Value, "\"([^\"]*)\"\\s+\"([^\"]*)\"" ) )
			{
				var key = kv.Groups[1].Value.ToLowerInvariant();
				if ( !ent.TryGetValue( key, out var values ) ) ent[key] = values = [];
				values.Add( kv.Groups[2].Value );
			}
			list.Add( ent );
		}
		return list;
	}

	public SortedSet<string> BrushMaterials()
	{
		var set = new SortedSet<string>( StringComparer.Ordinal );
		foreach ( var s in Encoding.UTF8.GetString( Lump( LumpTexdataStrings ) ).Split( '\0' ) )
			if ( !string.IsNullOrWhiteSpace( s ) ) set.Add( Paths.Norm( s ) );
		return set;
	}

	public List<string> StaticProps()
	{
		var names = new List<string>();
		var (offset, length) = lumps[LumpGameLump];
		if ( length < 4 ) return names;
		var dir = ReadRange( offset, length );
		var count = BitConverter.ToInt32( dir, 0 );
		for ( var i = 0; i < count && 4 + i * 16 + 16 <= dir.Length; i++ )
		{
			var at = 4 + i * 16;
			if ( BitConverter.ToInt32( dir, at ) != 0x73707270 ) continue; // 'sprp'
			var gOffset = BitConverter.ToInt32( dir, at + 8 );
			var gLength = BitConverter.ToInt32( dir, at + 12 );
			var blob = Lzma.DecompressSourceLump( ReadRange( gOffset, gLength ) );
			var n = BitConverter.ToInt32( blob, 0 );
			for ( var j = 0; j < n; j++ )
			{
				var start = 4 + j * 128;
				var end = Array.IndexOf( blob, (byte)0, start, 128 );
				names.Add( Paths.Norm( Encoding.UTF8.GetString( blob, start, (end < 0 ? start + 128 : end) - start ) ) );
			}
		}
		return names;
	}

	public readonly record struct StaticProp( string Model, System.Numerics.Vector3 Origin, System.Numerics.Vector3 Angles, int Solid, int Skin, float Scale, int Index,
		System.Numerics.Vector3? LightAt, int[] Leaves );

	/// <summary>Every static prop placement (sprp game lump, versions 4 to 11+).</summary>
	public List<StaticProp> StaticPropInstances()
	{
		var list = new List<StaticProp>();
		var (offset, length) = lumps[LumpGameLump];
		if ( length < 4 ) return list;
		var dir = ReadRange( offset, length );
		var count = BitConverter.ToInt32( dir, 0 );
		for ( var i = 0; i < count && 4 + i * 16 + 16 <= dir.Length; i++ )
		{
			var at = 4 + i * 16;
			if ( BitConverter.ToInt32( dir, at ) != 0x73707270 ) continue;
			var version = BitConverter.ToUInt16( dir, at + 6 );
			var blob = Lzma.DecompressSourceLump( ReadRange( BitConverter.ToInt32( dir, at + 8 ), BitConverter.ToInt32( dir, at + 12 ) ) );
			var pos = 0;
			var nNames = BitConverter.ToInt32( blob, pos ); pos += 4;
			var names = new string[nNames];
			for ( var j = 0; j < nNames; j++ )
			{
				var end = Array.IndexOf( blob, (byte)0, pos, 128 );
				names[j] = Paths.Norm( Encoding.UTF8.GetString( blob, pos, (end < 0 ? pos + 128 : end) - pos ) );
				pos += 128;
			}
			var nLeaves = BitConverter.ToInt32( blob, pos ); var leafAt = pos + 4; pos += 4 + nLeaves * 2;
			var nProps = BitConverter.ToInt32( blob, pos ); pos += 4;
			if ( nProps <= 0 ) continue;
			var size = (blob.Length - pos) / nProps;
			for ( var j = 0; j < nProps; j++ )
			{
				var b = pos + j * size;
				System.Numerics.Vector3 V( int o ) => new( BitConverter.ToSingle( blob, o ), BitConverter.ToSingle( blob, o + 4 ), BitConverter.ToSingle( blob, o + 8 ) );
				var type = BitConverter.ToUInt16( blob, b + 24 );
				var scale = version >= 11 && size >= 80 ? BitConverter.ToSingle( blob, b + 76 ) : 1f;
				if ( type >= names.Length ) continue;
				// the leaves vbsp found the prop in: the engine draws it when one of them is drawn
				int firstLeaf = BitConverter.ToUInt16( blob, b + 26 ), leafCount = BitConverter.ToUInt16( blob, b + 28 );
				var leaves = new int[firstLeaf + leafCount <= nLeaves ? leafCount : 0];
				for ( var k = 0; k < leaves.Length; k++ ) leaves[k] = BitConverter.ToUInt16( blob, leafAt + (firstLeaf + k) * 2 );
				list.Add( new StaticProp( names[type], V( b ), V( b + 12 ), blob[b + 30], BitConverter.ToInt32( blob, b + 32 ), scale is > 0.01f and < 100 ? scale : 1, j,
					// STATIC_PROP_USE_LIGHTING_ORIGIN: lit from a point the mapper chose
					(blob[b + 31] & 2) != 0 && size >= 56 ? V( b + 44 ) : null, leaves ) );
			}
		}
		return list;
	}

	public ZipArchive? Pak()
	{
		var raw = Lump( LumpPakfile, false );
		if ( raw.Length == 0 ) return null;
		try { return new ZipArchive( new MemoryStream( raw ), ZipArchiveMode.Read ); }
		catch ( InvalidDataException ) { return null; }
	}
}

static class Lzma
{
	/// <summary>Source's LZMA lump: "LZMA", actualSize, lzmaSize, 5 property bytes, raw LZMA stream.</summary>
	public static byte[] DecompressSourceLump( byte[] data )
	{
		if ( data.Length < 17 || data[0] != 'L' || data[1] != 'Z' || data[2] != 'M' || data[3] != 'A' )
			return data;
		var actual = BitConverter.ToUInt32( data, 4 );
		var packed = BitConverter.ToUInt32( data, 8 );
		var decoder = new SevenZip.Compression.LZMA.Decoder();
		decoder.SetDecoderProperties( data[12..17] );
		using var input = new MemoryStream( data, 17, (int)Math.Min( packed, (uint)(data.Length - 17) ) );
		using var output = new MemoryStream( (int)actual );
		decoder.Code( input, output, input.Length, actual, null );
		return output.ToArray();
	}
}

static class Paths
{
	public static string Norm( string path )
	{
		var p = path.Replace( '\\', '/' ).Trim().ToLowerInvariant();
		while ( p.Contains( "//" ) ) p = p.Replace( "//", "/" );
		return p.TrimStart( '/' );
	}

	public static string WithExt( string path, string ext )
	{
		var p = Norm( path );
		return System.IO.Path.GetExtension( p ) == ext ? p : p + ext;
	}
}
