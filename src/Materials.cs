using System.Numerics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>Converts Source materials (.vmt + .vtf) into s&box materials (.vmat + .tga) inside a project's Assets folder.</summary>
sealed class MaterialConverter( ScanResult content, string assetsRoot, Action<string> log )
{
	public bool FlipNormalGreen { get; init; } = true;
	public bool DetailTextures { get; init; } = true;   // Source 1 normal maps are DirectX style, s&box expects OpenGL style
	readonly Dictionary<string, string> done = new( StringComparer.Ordinal );    // source material -> vmat path
	readonly Dictionary<string, (int W, int H)?> textures = new( StringComparer.Ordinal );
	public readonly List<string> Problems = [];
	public int TexturesWritten, MaterialsWritten;
	/// <summary>The map's average env_cubemap colour (linear): what a shiny Source surface reflects on average.</summary>
	/// <summary>The world is drawn with GMod's own light and cubemaps (GmodDraw): the copies of its materials that vbsp made for
	/// each cubemap (maps/...) are only what a bullet or a footstep finds here, and need no reflections of their own.</summary>
	public bool WorldInGmodLight { get; set; }
	public System.Numerics.Vector3 EnvAverage { get; set; } = new( 0.25f );
	// while converting a variant for one spot of the map: the env_cubemap there, and the suffix of the variant's name
	System.Numerics.Vector3? envHere;
	System.Numerics.Vector3 envSquaresHere = System.Numerics.Vector3.One;
	/// <summary>How much more the average of the squares of what the cubemaps show is than the square of the average.</summary>
	public System.Numerics.Vector3 EnvSquares { get; set; } = System.Numerics.Vector3.One;
	string variantSuffix = "";
	readonly Dictionary<string, string> variants = new( StringComparer.Ordinal );
	readonly Dictionary<string, bool> envFoldable = new( StringComparer.Ordinal );

	// which source file a converted one came from, for files that exist in more than one place (an addon, a loose copy in the
	// GMod folder): kept next to the converted files, so one made from the wrong copy is made again
	Dictionary<string, string>? madeFrom;
	string MadeFromPath => Path.Combine( assetsRoot, "materials", "mapporter_sources.txt" );

	/// <summary>Whether an already converted file came from the source file GMod uses. Notes the right one if it didn't.</summary>
	bool FromSameFile( string target, string source )
	{
		source = Paths.Norm( source );
		if ( content.Sources.Where( s => s.Contains( source ) ).Take( 2 ).Count() < 2 || content.Read( source ) is not { } data ) return true;
		if ( madeFrom is null )
		{
			madeFrom = new( StringComparer.Ordinal );
			if ( File.Exists( MadeFromPath ) )
				foreach ( var l in File.ReadAllLines( MadeFromPath ) )
					if ( l.Split( '\t' ) is [var t, var h] ) madeFrom[t] = h;
		}
		var hash = System.Convert.ToHexString( System.IO.Hashing.XxHash64.Hash( data ) );
		if ( madeFrom.TryGetValue( target, out var had ) && had == hash ) return true;
		madeFrom[target] = hash;
		Directory.CreateDirectory( Path.GetDirectoryName( MadeFromPath )! );
		File.AppendAllText( MadeFromPath, $"{target}\t{hash}\n" );
		return false;
	}

	/// <summary>Whether a material has a normal map or phong shading, or null when there is no such material.</summary>
	public bool? HasNormalMap( string material ) => LoadVmt( material ) is not { } m ? null
		: m.Kv.TryGetValue( "$bumpmap", out var b ) && b.Trim().Length > 0 || m.Kv.TryGetValue( "$normalmap", out var n ) && n.Trim().Length > 0
			|| m.Kv.TryGetValue( "$phong", out var p ) && p.Trim() is not ("" or "0" or "false");

	/// <summary>Whether a material takes its shine from the nearest env_cubemap (so it looks different around the map).</summary>
	public bool UsesEnvCubemap( string material )
	{
		material = Paths.Norm( material );
		if ( envFoldable.TryGetValue( material, out var v ) ) return v;
		var vmt = LoadVmt( material );
		var ok = false;
		if ( vmt is { } m && m.Kv.TryGetValue( "$envmap", out var em ) && em.Trim().Equals( "env_cubemap", StringComparison.OrdinalIgnoreCase ) )
		{
			bool Flag( string k ) => m.Kv.TryGetValue( k, out var fv ) && fv.Trim() is "1" or "true";
			var alphaIsMask = Flag( "$selfillum" ) || Flag( "$basealphaenvmapmask" );
			ok = m.Shader is not ("unlitgeneric" or "unlittwotexture" or "sprite" or "spritecard" or "monitorscreen" or "water" or "worldvertextransition" or "lightmapped_4wayblend")
				&& !(Flag( "$alphatest" ) && !alphaIsMask) && !(Flag( "$translucent" ) && !alphaIsMask) && m.Shader != "refract";
		}
		return envFoldable[material] = ok;
	}

	/// <summary>Rounds a cubemap colour so nearby cubemaps share one texture, keeping its hue: brightness in 10% steps,
	/// each channel's share of the brightest in 5% steps (rounding each channel on its own turns dim grey-blue into cyan).</summary>
	public static System.Numerics.Vector3 QuantizeEnv( System.Numerics.Vector3 env )
	{
		var m = MathF.Max( env.X, MathF.Max( env.Y, env.Z ) );
		if ( m < 0.002f ) return System.Numerics.Vector3.Zero;
		var mq = MathF.Pow( 1.1f, MathF.Round( MathF.Log( m ) / MathF.Log( 1.1f ) ) );
		float R( float c ) => MathF.Round( Math.Clamp( c / m, 0, 1 ) * 20 ) / 20 * mq;
		return new( R( env.X ), R( env.Y ), R( env.Z ) );
	}

	public static string EnvKey( System.Numerics.Vector3 q ) => $"{q.X:0.####}_{q.Y:0.####}_{q.Z:0.####}".Replace( '.', 'p' ).Replace( '-', 'm' );

	/// <summary>Source picks the env_cubemap nearest the model: a copy of the material that reflects that one's colour.</summary>
	public string GetWithEnv( string material, System.Numerics.Vector3 env, string key, System.Numerics.Vector3 squares )
	{
		material = Paths.Norm( material );
		var id = material + "|" + key;
		if ( variants.TryGetValue( id, out var path ) ) return path;
		envHere = env; envSquaresHere = squares; variantSuffix = "_cm" + key;
		try { path = Convert( material ); }
		finally { envHere = null; variantSuffix = ""; }
		return variants[id] = path;
	}

	// while converting a copy for something that is only ever seen from far away: how many steps down the textures' mips
	float farLod; bool farByAlpha;
	string FarName => farLod > 0 ? $"_far{farLod * 100:0}" : "";
	Vtf.Image Decoded( byte[] vtf, bool normal = false, float finer = 0 ) => farLod > 0 ? Vtf.DecodeFar( vtf, farLod + finer, normal, farByAlpha ) : Vtf.Decode( vtf );

	/// <summary>The texture of a material converted under its own name: its size and how many mips the game has of it.
	/// Null for one that has none, or that isn't drawn from a plain texture.</summary>
	public (int W, int H, int Mips)? FarSource( string vmat )
	{
		if ( vmat.StartsWith( "materials/tools/" ) || LoadVmt( vmat["materials/".Length..^".vmat".Length] ) is not { } m || m.Shader.StartsWith( "water" ) || m.Shader == "refract" ) return null;
		if ( !m.Kv.TryGetValue( "$basetexture", out var src ) || content.Read( Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( src ), @"^materials/", "" ), ".vtf" ) ) is not { } data ) return null;
		return Vtf.Sizes( data ) is { Mips: > 1 } s ? s : null;
	}

	/// <summary>A copy of a converted material as it looks in GMod from far away (see <see cref="SkyFar"/>), lod steps down its mips.</summary>
	public string GetFar( string vmat, float lod )
	{
		var material = vmat["materials/".Length..^".vmat".Length];
		var id = $"{material}|far{lod:0.##}";
		if ( variants.TryGetValue( id, out var path ) ) return path;
		bool On( string k ) => LoadVmt( material )!.Value.Kv.TryGetValue( k, out var v ) && v.Trim() is "1" or "true";
		farLod = lod; farByAlpha = On( "$translucent" ) || On( "$alphatest" ); variantSuffix = FarName;
		try { path = Convert( material ); }
		finally { farLod = 0; farByAlpha = false; variantSuffix = ""; }
		return variants[id] = path;
	}

	static readonly Dictionary<string, string> ToolMaterials = new()
	{
		["tools/toolsnodraw"] = "materials/tools/toolsnodraw.vmat",
		["tools/toolsskybox"] = "materials/tools/toolsskybox.vmat",
		["tools/toolsskybox2d"] = "materials/tools/toolsskybox.vmat",
		["tools/toolsclip"] = "materials/tools/toolsclip.vmat",
		["tools/toolsplayerclip"] = "materials/tools/toolsplayerclip.vmat",
		["tools/toolsnpcclip"] = "materials/tools/toolsnpcclip.vmat",
		["tools/toolstrigger"] = "materials/tools/toolstrigger.vmat",
		["tools/toolsinvisible"] = "materials/tools/toolsinvisible.vmat",
		["tools/toolsinvisibleladder"] = "materials/tools/toolsinvisibleladder.vmat",
		["tools/toolsblocklight"] = "materials/tools/toolsblocklight.vmat",
		["tools/toolsblockbullets"] = "materials/tools/toolsblockbullets.vmat",
		["tools/toolsblock_los"] = "materials/tools/toolsblock_los.vmat",
		["tools/toolsoccluder"] = "materials/tools/toolsoccluder.vmat",
		["tools/toolsareaportal"] = "materials/tools/toolsnodraw.vmat",
		["tools/toolsskip"] = "materials/tools/toolsskip.vmat",
		["tools/toolshint"] = "materials/tools/toolsskip.vmat",
		["tools/toolsfog"] = "materials/tools/toolsfog.vmat",
	};

	readonly Dictionary<string, bool> seeThrough = new( StringComparer.Ordinal );

	/// <summary>True when a converted .vmat lets light through (translucent, alpha tested or additive).</summary>
	public bool IsSeeThrough( string vmat )
	{
		if ( seeThrough.TryGetValue( vmat, out var v ) ) return v;
		var path = Path.Combine( assetsRoot, vmat );
		var text = File.Exists( path ) ? File.ReadAllText( path ) : "";
		return seeThrough[vmat] = text.Contains( "F_TRANSLUCENT" ) || text.Contains( "F_ALPHA_TEST" ) || text.Contains( "F_ADDITIVE_BLEND" ) || text.Contains( "g_flOpacityScale" );
	}

	public static bool IsSkippedFace( string material ) => material is "tools/toolshint" or "tools/toolsskip" or "tools/toolsareaportal" or "tools/toolsoccluder" or "tools/toolsorigin";

	/// <summary>The .vmat path (project-relative) for a source material, converting it on first use.</summary>
	public string Get( string material )
	{
		material = Paths.Norm( material );
		if ( done.TryGetValue( material, out var path ) ) return path;
		path = material.EndsWith( BlendMark ) ? Blended( Get( material[..^BlendMark.Length] ) ) : Convert( material );
		done[material] = path;
		return path;
	}

	/// <summary>Added to a material's name to get its see-through twin, for what fades or is drawn part transparent. s&box
	/// fades a solid material by leaving out pixels (alpha to coverage); only a translucent one blends smoothly.</summary>
	public const string BlendMark = "|blend";

	public string Blended( string vmat )
	{
		var source = Path.Combine( assetsRoot, vmat );
		if ( vmat.StartsWith( "materials/tools/" ) || !File.Exists( source ) || IsSeeThrough( vmat ) ) return vmat;
		var text = File.ReadAllText( source );
		var shader = Regex.Match( text, "\tshader \"standard\\.vfx\"\r?\n" );
		if ( !shader.Success ) return vmat;
		text = text.Insert( shader.Index + shader.Length, "\tF_TRANSLUCENT 1\n" );
		var target = vmat[..^".vmat".Length] + "_blend.vmat";
		var path = Path.Combine( assetsRoot, target );
		if ( !File.Exists( path ) || File.ReadAllText( path ) != text ) { File.WriteAllText( path, text ); MaterialsWritten++; }
		return target;
	}

	/// <summary>A GMod material as its .vmt has it: its shader and its settings.</summary>
	public (string Shader, Dictionary<string, string> Kv)? Source( string material ) => LoadVmt( Paths.Norm( material ) );

	(string Shader, Dictionary<string, string> Kv)? LoadVmt( string material, int depth = 0 )
	{
		var file = Paths.WithExt( "materials/" + material, ".vmt" );
		var data = content.Read( file );
		if ( data is null )
		{
			// cubemap-patched copies vbsp makes: maps/<map>/<material>_x_y_z
			var m = Regex.Match( material, @"^maps/[^/]+/(.*?)(_-?\d+_-?\d+_-?\d+)?$" );
			if ( m.Success && depth < 4 ) return LoadVmt( m.Groups[1].Value, depth + 1 );
			return null;
		}
		var (shader, kv) = Scanner.ParseVmt( Encoding.UTF8.GetString( data ) );
		if ( shader == "patch" && kv.TryGetValue( "include", out var inc ) && depth < 4 )
		{
			var baseMat = Regex.Replace( Paths.Norm( inc ), @"^materials/", "" );
			baseMat = Regex.Replace( baseMat, @"\.vmt$", "" );
			var b = LoadVmt( baseMat, depth + 1 );
			if ( b is null ) return null;
			var merged = new Dictionary<string, string>( b.Value.Kv, StringComparer.OrdinalIgnoreCase );
			foreach ( var (k, v) in kv ) if ( k != "include" ) merged[k] = v;
			return (b.Value.Shader, merged);
		}
		return (shader, kv);
	}

	/// <summary>A Source water material as s&box's own water: the .vmat, and the fog a swimmer sees.</summary>
	public sealed record WaterLook( string Vmat, float FogStart, float FogEnd );

	/// <summary>Whether a face with this material is a water or slime level (vbsp's %compilewater and %compileslime), or the
	/// underside vbsp adds to one.</summary>
	public bool IsWaterLevel( string material ) => LoadVmt( Paths.Norm( material ) ) is { } v
		&& (v.Shader.StartsWith( "water" ) || v.Kv.GetValueOrDefault( "%compilewater" ) == "1" || v.Kv.GetValueOrDefault( "%compileslime" ) == "1");

	/// <summary>s&box's water material for a material of Source's Water shader; null for anything else.
	/// tileSize: how many units of the world the texture covers. gmodHdr: whether GMod draws this map in HDR.</summary>
	public WaterLook? WaterSurface( string material, float tileSize, bool gmodHdr )
	{
		material = Paths.Norm( material );
		if ( LoadVmt( material ) is not { } vmt || !vmt.Shader.StartsWith( "water" ) ) return null;
		var kv = vmt.Kv;
		static float Num( string? s, float d ) => s is not null && Regex.Match( s, @"-?\d*\.?\d+" ) is { Success: true } x ? float.Parse( x.Value, CultureInfo.InvariantCulture ) : d;
		bool On( string k ) => Num( kv.GetValueOrDefault( k ), 0 ) != 0;
		static string N( float v ) => v.ToString( "0.######", CultureInfo.InvariantCulture );

		// "cheap" water, and water without a refraction texture, is opaque: its fog colour under a reflection. Otherwise the
		// world shows through, fading into the fog colour with depth.
		var cheap = On( "$forcecheap" );
		var opaque = cheap || !kv.ContainsKey( "$refracttexture" );
		var fog = kv.GetValueOrDefault( "$fogcolor", "{40 60 70}" );
		// water.shader takes SurfaceColor as linear light (s&box's other shaders convert their colours themselves). Source converts
		// $fogcolor from gamma, except for cheap water on an LDR map, where WaterCheap_ps2x.fxc uses its RGB as linear light.
		var rgb = Regex.Matches( ColorVec( fog ), @"\d+\.\d+" ).Take( 3 ).Select( x => float.Parse( x.Value, CultureInfo.InvariantCulture ) )
			.Select( c => cheap && !gmodHdr ? c : MathF.Pow( c, 2.2f ) ).ToArray();
		var surface = string.Create( CultureInfo.InvariantCulture, $"[{rgb[0]:0.000000} {rgb[1]:0.000000} {rgb[2]:0.000000} 0.000000]" );
		var start = Math.Max( 0, Num( kv.GetValueOrDefault( "$fogstart" ), 0 ) );
		var end = Math.Max( start + 1, Num( kv.GetValueOrDefault( "$fogend" ), 128 ) );

		var scale = Num( kv.GetValueOrDefault( "$scale" ), 1 );
		var tile = Math.Clamp( tileSize / (scale > 0 ? scale : 1), 1, 4096 );
		// Source scrolls the normal map in textures a second, s&box's layers cover speed / sqrt( tile ) a second
		var scroll = MathF.Max( MathF.Abs( Num( kv.GetValueOrDefault( "$scroll1" ), 0 ) ), MathF.Abs( Num( kv.GetValueOrDefault( "mapporter_bumpscroll" ), 0 ) ) );
		var speed = scroll > 0 ? Math.Clamp( scroll * MathF.Sqrt( tile ), 0, 10 ) : 1;

		var target = $"materials/{material}_{tile:0}{(gmodHdr ? "_hdr" : "")}.water.vmat";
		var sb = new StringBuilder();
		sb.AppendLine( "// Converted from Source material by MapPorter (water v2)" );
		sb.AppendLine( $"// source: materials/{material}.vmt ({vmt.Shader})" );
		sb.AppendLine( "Layer0" );
		sb.AppendLine( "{" );
		sb.AppendLine( "\tshader \"shaders/water.shader\"" );
		sb.AppendLine( "\tF_CAUSTICS 0" );
		if ( kv.TryGetValue( "$normalmap", out var nm ) && nm.Length > 0 && Texture( nm, "", true, false ) is { } normal ) Line( sb, "DetailNormal", normal );
		else Line( sb, "DetailNormal", "textures/water/waternormals01.png" );
		Line( sb, "DetailScale", N( tile ) );
		Line( sb, "DetailSpeed", N( speed ) );
		// water.shader scales a normal's slope by 0.3 x strength over two samples; Source uses the slope as it is (2 x)
		Line( sb, "DetailStrength", "3.333" );
		Line( sb, "g_bFogEnabled", "1" );
		Line( sb, "g_fRoughness", "0" );
		Line( sb, "RefractionStrength", "1" );
		Line( sb, "Opacity", opaque ? "1" : "0" );
		Line( sb, "SurfaceColor", surface );
		Line( sb, "UndersideColor", surface );
		Line( sb, "UndersideOpacity", "0" );
		Line( sb, "WaterFogColor", ColorVec( fog ) );
		Line( sb, "WaterFogDepthCurve", "1" );
		Line( sb, "WaterFogDepthRange", $"[{N( start )} {N( end )}]" );
		sb.AppendLine( "}" );
		var path = Path.Combine( assetsRoot, target );
		if ( !File.Exists( path ) || File.ReadAllText( path ) != sb.ToString() )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path )! );
			File.WriteAllText( path, sb.ToString() );
			MaterialsWritten++;
		}
		return new( target, start, end );
	}

	string Convert( string material )
	{
		if ( ToolMaterials.TryGetValue( material, out var tool ) ) return tool;
		// Source draws tools/toolsblack as a solid unlit black surface; s&box's tool material of that name isn't drawn in game
		if ( material == "tools/toolsblack" )
		{
			const string blackVmat = "materials/mapporter/toolsblack.vmat";
			var bp = Path.Combine( assetsRoot, blackVmat );
			if ( !File.Exists( bp ) )
			{
				Directory.CreateDirectory( Path.GetDirectoryName( bp )! );
				File.WriteAllText( bp, "// MapPorter: Source's tools/toolsblack, a solid black surface\nLayer0\n{\n\tshader \"standard.vfx\"\n\tTextureColor \"[0.000000 0.000000 0.000000 1.000000]\"\n\tTextureRoughness \"[1.000000 1.000000 1.000000 0.000000]\"\n\tTextureMetalness \"[0.000000 0.000000 0.000000 0.000000]\"\n}\n" );
			}
			return blackVmat;
		}
		var target = $"materials/{material}{variantSuffix}.vmat";
		var vmt = LoadVmt( material );
		if ( vmt is null )
		{
			Problems.Add( $"material not found: {material}" );
			return "materials/dev/reflectivity_50.vmat";
		}
		var (shader, kv) = vmt.Value;
		if ( kv.TryGetValue( "%compilenodraw", out var nd ) && nd == "1" ) return "materials/tools/toolsnodraw.vmat";
		if ( kv.TryGetValue( "%compileclip", out var cl ) && cl == "1" ) return "materials/tools/toolsclip.vmat";
		if ( kv.TryGetValue( "%compilesky", out var sk ) && sk == "1" ) return "materials/tools/toolsskybox.vmat";

		var outPath = Path.Combine( assetsRoot, target );
		// v15 only changed materials with values for some hardware only (">=DX90" blocks, "srgb?" keys), v16 only those with
		// $basealphaenvmapmask, v17 only those with a glowing detail texture or $nofog
		var glowDetail = kv.GetValueOrDefault( "$detailblendmode", "0" ).Trim() == "5" && kv.GetValueOrDefault( "$detail", "" ).Trim().Length > 0;
		// v20 only changed props: Source's VertexLitGeneric has no shine of its own, only its $envmap, which is already in the glow
		// texture, so props are fully rough. s&box reflects nothing else on them: a converted map has no EnvmapProbe (vbsp takes the
		// env_cubemaps out of the entities), and without one its shader adds no reflection at all.
		var prop = shader == "vertexlitgeneric" && !(kv.ContainsKey( "$envmap" ) && kv.TryGetValue( "$translucent", out var glass ) && glass.Trim() is "1" or "true");
		var Marker = $"// Converted from Source material by MapPorter (materials v{(prop ? 20 : glowDetail || Flag( "$nofog" ) ? 17 : Flag( "$basealphaenvmapmask" ) ? 16 : kv.ContainsKey( "mapporter_conditional" ) ? 15 : 14)})";
		// v12 only changed $additive materials (they now also declare F_TRANSLUCENT), so v11 files of other materials still stand
		var additiveMat = kv.TryGetValue( "$additive", out var addv ) && addv.Trim() is not ("" or "0");
		// still good if it's from this version, from the file GMod uses, and none of its textures has gone missing
		var have = File.Exists( outPath ) ? File.ReadAllLines( outPath ) : [];
		var whole = have.SelectMany( l => Regex.Matches( l, "\"(materials/[^\"]+\\.tga)\"" ) ).Select( m => m.Groups[1].Value )
			.All( t => t.StartsWith( "materials/default/" ) || File.Exists( Path.Combine( assetsRoot, t ) ) );
		if ( have.FirstOrDefault() == Marker && whole && FromSameFile( target, $"materials/{material}.vmt" ) ) return target; // converted by an earlier map
		var sb = new StringBuilder();
		sb.AppendLine( Marker );
		sb.AppendLine( $"// source: materials/{material}.vmt ({shader})" );
		sb.AppendLine( "Layer0" );
		sb.AppendLine( "{" );

		bool Flag( string k ) => kv.TryGetValue( k, out var v ) && v.Trim() is "1" or "true";
		string? Tex( string key, string suffix, bool normal = false, bool alphaAsMask = false )
		{
			if ( !kv.TryGetValue( key, out var src ) || src.Length == 0 ) return null;
			return Texture( src, suffix, normal, alphaAsMask );
		}

		var isBlend = shader is "worldvertextransition" or "lightmapped_4wayblend" || kv.ContainsKey( "$basetexture2" ) && shader == "lightmappedgeneric";
		if ( isBlend && kv.ContainsKey( "$basetexture2" ) )
		{
			sb.AppendLine( "\tshader \"blendable.vfx\"" );
			sb.AppendLine( "\tF_MULTIBLEND 1" );
			Line( sb, "TextureColorA", Tex( "$basetexture", "" ) ?? "materials/default/default_color.tga" );
			if ( Tex( "$bumpmap", "", true ) is { } na ) Line( sb, "TextureNormalA", na );
			Line( sb, "TextureColorB", Tex( "$basetexture2", "" ) ?? "materials/default/default_color.tga" );
			if ( Tex( "$bumpmap2", "", true ) is { } nb ) Line( sb, "TextureNormalB", nb );
			Line( sb, "g_flBlendSoftnessB", "0.5" );
		}
		else if ( shader is "unlitgeneric" or "unlittwotexture" or "sprite" or "spritecard" or "monitorscreen" )
		{
			// s&box's unlit shader is for screen-space UI: in the world an unlit surface is a fully self-lit standard one
			// (the colour stays the albedo, so an entity's render colour still tints it)
			sb.AppendLine( "\tshader \"standard.vfx\"" );
			Line( sb, "TextureColor", Tex( "$basetexture", "" ) ?? "materials/default/default_color.tga" );
			if ( Flag( "$translucent" ) || Flag( "$additive" ) || Flag( "$alphatest" ) )
			{
				// s&box only sorts a material as see-through (out of the opaque and depth passes) when it declares F_TRANSLUCENT:
				// additive alone is drawn as opaque and hides everything behind it
				sb.AppendLine( "\tF_TRANSLUCENT 1" );
				if ( Flag( "$additive" ) ) sb.AppendLine( "\tF_ADDITIVE_BLEND 1" );
				if ( Tex( "$basetexture", "_trans", alphaAsMask: true ) is { } tr ) Line( sb, "TextureTranslucency", tr );
			}
			if ( Flag( "$nocull" ) ) sb.AppendLine( "\tF_RENDER_BACKFACES 1" );
			sb.AppendLine( "\tF_SELF_ILLUM 1" );
			var glow = glowDetail ? GlowDetail( kv, Tex( "$basetexture", "" ) ) : null;
			Line( sb, "TextureSelfIllumMask", glow ?? "[1.000000 1.000000 1.000000 0.000000]" );
			Line( sb, "g_flSelfIllumAlbedoFactor", glow is null ? "1" : "0" );
			Line( sb, "TextureRoughness", "[1.000000 1.000000 1.000000 0.000000]" );
			Line( sb, "TextureMetalness", "[0.000000 0.000000 0.000000 0.000000]" );
		}
		else if ( shader is "water" )
		{
			// s&box has no Source-style water shader on meshes: a dark, glossy, translucent surface stands in for
			// water that isn't a flat level (see WaterSurface for s&box's own water)
			sb.AppendLine( "\tshader \"standard.vfx\"" );
			sb.AppendLine( "\tF_TRANSLUCENT 1" );
			Line( sb, "TextureColor", "materials/default/default_color.tga" );
			if ( Tex( "$normalmap", "", true ) is { } wn ) Line( sb, "TextureNormal", wn );
			var fog = kv.GetValueOrDefault( "$fogcolor", "{40 60 70}" );
			Line( sb, "g_vColorTint", ColorVec( fog ) );
			Line( sb, "g_flOpacityScale", "0.6" );
		}
		else
		{
			sb.AppendLine( "\tshader \"standard.vfx\"" );
			var selfIllum = Flag( "$selfillum" );
			// as in Source: when the base texture's alpha is a self-illumination or envmap mask it is not opacity
			var alphaIsMask = selfIllum || Flag( "$basealphaenvmapmask" );
			var alphaTest = Flag( "$alphatest" ) && !alphaIsMask;
			var translucent = (Flag( "$translucent" ) && !alphaIsMask) || shader == "refract";
			// Source's $additive blends ONE,ONE (SRC_ALPHA,ONE when the base texture has alpha). s&box only sorts a material as
			// see-through, out of the opaque and depth passes, when it declares F_TRANSLUCENT: additive alone draws as opaque
			var additive = Flag( "$additive" ) && !alphaTest;
			var translucentFeature = translucent || additive;
			if ( alphaTest ) { sb.AppendLine( "\tF_ALPHA_TEST 1" ); Line( sb, "g_flAlphaTestReference", kv.GetValueOrDefault( "$alphatestreference", "0.5" ) ); }
			else if ( translucentFeature ) sb.AppendLine( "\tF_TRANSLUCENT 1" );
			if ( additive ) sb.AppendLine( "\tF_ADDITIVE_BLEND 1" );
			if ( Flag( "$nocull" ) ) sb.AppendLine( "\tF_RENDER_BACKFACES 1" );
			// Source adds the env_cubemap reflection on top of the lit surface, unlit: base x lightmap + cubemap x $envmaptint
			// x mask. That is s&box's self-illumination with no albedo factor: the reflection (at the nearest cubemap's average
			// colour) becomes the self-illum texture. A material that already self-illuminates gets it folded into its colour.
			var envRefl = !alphaTest && !translucent && !(WorldInGmodLight && material.StartsWith( "maps/" )) && kv.ContainsKey( "$envmap" ) ? EnvTexture( shader, kv, !selfIllum ) : null;
			Line( sb, "TextureColor", (selfIllum ? envRefl : null) ?? Tex( "$basetexture", "" ) ?? "materials/default/default_color.tga" );
			// $detailblendmode 5 adds the detail texture on top of the lit surface, unlit (TextureCombinePostLighting)
			if ( glowDetail && !selfIllum && GlowDetail( kv, envRefl ) is { } glow )
			{
				sb.AppendLine( "\tF_SELF_ILLUM 1" );
				Line( sb, "TextureSelfIllumMask", glow );
				Line( sb, "g_flSelfIllumAlbedoFactor", "0" );
			}
			else if ( envRefl is not null && !selfIllum )
			{
				sb.AppendLine( "\tF_SELF_ILLUM 1" );
				Line( sb, "TextureSelfIllumMask", envRefl );
				Line( sb, "g_flSelfIllumAlbedoFactor", "0" );
			}
			if ( (Tex( "$bumpmap", "", true ) ?? Tex( "$normalmap", "", true )) is { } n ) Line( sb, "TextureNormal", n );
			// s&box takes opacity from a separate translucency texture, not the color alpha
			if ( (alphaTest || translucentFeature) && Tex( "$basetexture", "_trans", alphaAsMask: true ) is { } trans ) Line( sb, "TextureTranslucency", trans );
			if ( selfIllum )
			{
				sb.AppendLine( "\tF_SELF_ILLUM 1" );
				Line( sb, "TextureSelfIllumMask", Tex( "$selfillummask", "" ) ?? Tex( "$basetexture", "_selfillum", alphaAsMask: true ) ?? "materials/default/default_color.tga" );
			}
			// Source detail textures: mod2x ($detailblendmode 0) matches s&box's Mod2X detail mode
			// off for now: materials with s&box's detail feature drew nothing in the editor
			if ( DetailTextures && kv.TryGetValue( "$detail", out _ ) && kv.GetValueOrDefault( "$detailblendmode", "0" ).Trim() == "0" && Tex( "$detail", "" ) is { } det )
			{
				sb.AppendLine( "\tF_DETAIL_TEXTURE 1" );
				Line( sb, "TextureDetail", det );
				var ds = float.TryParse( kv.GetValueOrDefault( "$detailscale", "4" ), NumberStyles.Float, CultureInfo.InvariantCulture, out var dsv ) ? dsv : 4;
				var df = float.TryParse( kv.GetValueOrDefault( "$detailblendfactor", "1" ), NumberStyles.Float, CultureInfo.InvariantCulture, out var dfv ) ? dfv : 1;
				Line( sb, "g_vDetailTexCoordScale", string.Create( CultureInfo.InvariantCulture, $"[{ds:0.######} {ds:0.######}]" ) );
				Line( sb, "g_flDetailBlendFactor", df.ToString( "0.###", CultureInfo.InvariantCulture ) );
			}
			// Source has no roughness: shiny ($envmap) materials get a smoother surface than matte ones
			var shiny = kv.ContainsKey( "$envmap" );
			Line( sb, "TextureRoughness", prop ? "[1.000000 1.000000 1.000000 0.000000]" : shiny ? "[0.350000 0.350000 0.350000 0.000000]" : "[0.850000 0.850000 0.850000 0.000000]" );
			if ( kv.TryGetValue( "$color", out var col ) || kv.TryGetValue( "$color2", out col ) ) Line( sb, "g_vColorTint", ColorVec( col ) );
			if ( kv.TryGetValue( "$alpha", out var a ) && float.TryParse( a, CultureInfo.InvariantCulture, out var av ) && av < 1 )
			{
				if ( !translucentFeature ) sb.AppendLine( "\tF_TRANSLUCENT 1" );
				Line( sb, "g_flOpacityScale", av.ToString( "0.###", CultureInfo.InvariantCulture ) );
			}
		}
		if ( Flag( "$nofog" ) && shader is not "water" ) Line( sb, "g_bFogEnabled", "0" );
		sb.AppendLine( "}" );
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		File.WriteAllText( outPath, sb.ToString() );
		MaterialsWritten++;
		return target;
	}

	static void Line( StringBuilder sb, string key, string value ) => sb.AppendLine( $"\t{key} \"{value}\"" );

	static string ColorVec( string s )
	{
		var nums = Regex.Matches( s, @"-?\d*\.?\d+" ).Select( m => float.Parse( m.Value, CultureInfo.InvariantCulture ) ).ToList();
		while ( nums.Count < 3 ) nums.Add( 1 );
		var scale = s.Contains( '{' ) ? 1 / 255f : 1;
		return string.Create( CultureInfo.InvariantCulture, $"[{nums[0] * scale:0.000000} {nums[1] * scale:0.000000} {nums[2] * scale:0.000000} 0.000000]" );
	}

	static float ToLinear( byte c ) => MathF.Pow( c / 255f, 2.2f );
	static byte ToGamma( float v ) => (byte)Math.Clamp( MathF.Round( MathF.Pow( Math.Clamp( v, 0, 1 ), 1 / 2.2f ) * 255 ), 0, 255 );

	Vtf.Image? LoadVtf( string source, float finer = 0 )
	{
		var vtf = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( source ), @"^materials/", "" ), ".vtf" );
		var data = content.Read( vtf );
		if ( data is null ) return null;
		try { return Decoded( data, false, finer ); }
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException ) { return null; }
	}

	/// <summary>A detail texture as the light it adds: tiled $detailscale times over the base texture's square, times
	/// $detailblendfactor. On top of another texture (one MapPorter wrote) when there is one.</summary>
	string? GlowDetail( Dictionary<string, string> kv, string? over )
	{
		float Num( string k, float d ) => kv.TryGetValue( k, out var v ) && float.TryParse( v.Trim().Trim( '[', ']' ).Split( ' ' )[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : d;
		var scale = Num( "$detailscale", 4 ); var factor = Num( "$detailblendfactor", 1 );
		if ( scale <= 0 || factor <= 0 ) return null;
		var vtf = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( kv["$detail"] ), @"^materials/", "" ), ".vtf" );
		var outRel = string.Create( CultureInfo.InvariantCulture, $"{vtf[..^4]}_glow_{scale:0.###}_{factor:0.###}" ).Replace( '.', 'p' ) + FarName + ".tga";
		if ( over is not null ) outRel = $"{over[..^4]}_with_{Path.GetFileName( outRel )}";
		var outPath = Path.Combine( assetsRoot, outRel );
		if ( FromSameFile( outRel, vtf ) && File.Exists( outPath ) ) return outRel;
		var under = over is null ? null : Vtf.ReadTga( Path.Combine( assetsRoot, over ) );
		if ( over is not null && under is null ) return null;
		if ( LoadVtf( kv["$detail"], MathF.Log2( scale ) ) is not { } img ) { Problems.Add( $"texture not found: {vtf}" ); return null; }
		int w = Math.Clamp( (int)(img.Width * MathF.Max( 1, scale )), 4, 2048 ), h = Math.Clamp( (int)(img.Height * MathF.Max( 1, scale )), 4, 2048 );
		if ( under is not null ) { w = Math.Max( w, under.Width ); h = Math.Max( h, under.Height ); }
		var rgba = new byte[w * h * 4];
		for ( var y = 0; y < h; y++ )
			for ( var x = 0; x < w; x++ )
			{
				var s = (int)((x + 0.5f) / w * scale * img.Width) % img.Width; var t = (int)((y + 0.5f) / h * scale * img.Height) % img.Height;
				int from = (t * img.Width + s) * 4, to = (y * w + x) * 4;
				var at = under is null ? 0 : (y * under.Height / h * under.Width + x * under.Width / w) * 4;
				for ( var c = 0; c < 3; c++ )
					rgba[to + c] = factor == 1 && under is null ? img.Rgba[from + c]
						: ToGamma( ToLinear( img.Rgba[from + c] ) * factor + (under is null ? 0 : ToLinear( under.Rgba[at + c] )) );
				rgba[to + 3] = 255;
			}
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		Vtf.WriteTga( outPath, w, h, rgba, false );
		TexturesWritten++;
		return outRel;
	}

	/// <summary>Source's cubemap reflection, $envmaptint x mask x environment: on its own (reflectionOnly, for the
	/// self-illum texture) or added to the base texture.</summary>
	string? EnvTexture( string shader, Dictionary<string, string> kv, bool reflectionOnly )
	{
		if ( !kv.TryGetValue( "$basetexture", out var bsrc ) || bsrc.Length == 0 ) return null;
		var tint = new System.Numerics.Vector3( 1 );
		if ( kv.TryGetValue( "$envmaptint", out var ts ) )
		{
			var nums = Regex.Matches( ts, @"-?\d*\.?\d+" ).Select( m => float.Parse( m.Value, CultureInfo.InvariantCulture ) ).ToList();
			if ( nums.Count == 1 ) tint = new( nums[0] );
			else if ( nums.Count >= 3 ) tint = new( nums[0], nums[1], nums[2] );
			if ( ts.Contains( '{' ) ) tint /= 255f;
		}
		// the engine takes a model material's tint as a gamma colour (SetEnvMapTintPixelShaderDynamicStateGammaToLinear in
		// VertexLitGeneric: 0.3 reflects 7%), a brush material's as it is (LightmappedGeneric)
		if ( shader.StartsWith( "vertexlit" ) )
		{
			static float Lin( float v ) => v > 1 ? v : MathF.Pow( MathF.Max( 0, v ), 2.2f );
			tint = new( Lin( tint.X ), Lin( tint.Y ), Lin( tint.Z ) );
		}
		if ( tint.X + tint.Y + tint.Z <= 0.0005f ) return null;
		float Num( string k, float d ) => kv.TryGetValue( k, out var v ) && float.TryParse( v.Trim().Trim( '[', ']' ), NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : d;
		// $envmapcontrast squares what each spot reflects, and the average of the squares is more than the square of the average:
		// the lamps in a dark room still show
		var squares = shader.StartsWith( "vertexlit" ) ? envHere is null ? EnvSquares : envSquaresHere : System.Numerics.Vector3.One;
		// a named cubemap texture reflects its own average; "env_cubemap" reflects the nearest one's (or the map's)
		var env = envHere ?? EnvAverage;
		if ( kv.TryGetValue( "$envmap", out var em ) && !em.Trim().Equals( "env_cubemap", StringComparison.OrdinalIgnoreCase ) && content.Read( Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( em ), @"^materials/", "" ), ".vtf" ) ) is { } edata && Vtf.CubeAverage( edata ) is { } eavg )
		{
			env = eavg;
			if ( squares != System.Numerics.Vector3.One ) squares = Vtf.CubeSquares( edata );
		}
		var contrast = Num( "$envmapcontrast", 0 ); var saturation = Num( "$envmapsaturation", 1 );
		var stem = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( bsrc ), @"^materials/", "" ), ".vtf" )[..^4];
		var key = string.Create( CultureInfo.InvariantCulture, $"{tint.X:0.####}_{tint.Y:0.####}_{tint.Z:0.####}{(contrast != 0 ? $"_c{contrast:0.##}{(squares != System.Numerics.Vector3.One ? "sq" : "")}" : "")}{(saturation != 1 ? $"_s{saturation:0.##}" : "")}" ).Replace( '.', 'p' );
		// $basealphaenvmapmask reads the mask inverted: "specularFactor *= 1.0 - baseColor.a" in both VertexLitGeneric's and
		// LightmappedGeneric's pixel shader. The $phong shader is another one, where the alpha masks as it is.
		var phong = Flag( "$phong" ) && shader.StartsWith( "vertexlit" );
		var baseAlpha = Flag( "$basealphaenvmapmask" ) && !(shader.StartsWith( "vertexlit" ) && Flag( "$normalmapalphaenvmapmask" ) && kv.ContainsKey( "$bumpmap" ));
		// "has a normal map and $basealphaenvmapmask. Must use $normalmapalphaenvmapmask to get specular": no reflection at all
		if ( baseAlpha && !phong && shader.StartsWith( "vertexlit" ) && kv.ContainsKey( "$bumpmap" ) ) return null;
		var maskMode = baseAlpha ? phong ? "a" : "b" : Flag( "$normalmapalphaenvmapmask" ) ? "n" : kv.ContainsKey( "$envmapmask" ) ? "m" : "1";
		// in steps of 0.05: nearby cubemaps of a room share one texture
		env = QuantizeEnv( env );
		var envKey = EnvKey( env );
		var outRel = $"{stem}_{(reflectionOnly ? "refl" : "env")}{maskMode}_l{key}_e{envKey}{FarName}.tga";
		var outPath = Path.Combine( assetsRoot, outRel );
		if ( FromSameFile( outRel, stem + ".vtf" ) && File.Exists( outPath ) ) return outRel;
		var img = LoadVtf( bsrc );
		if ( img is null ) return null;
		Vtf.Image? mask = maskMode switch
		{
			"n" => kv.TryGetValue( "$bumpmap", out var bm ) ? LoadVtf( bm ) : null,
			"m" => LoadVtf( kv["$envmapmask"] ),
			_ => null,
		};
		if ( maskMode is "n" or "m" && mask is null ) maskMode = "1";
		var add = tint * env;
		var rgba = (byte[])img.Rgba.Clone();
		for ( var y = 0; y < img.Height; y++ )
			for ( var x = 0; x < img.Width; x++ )
			{
				var i = (y * img.Width + x) * 4;
				float m = 1;
				// (without an alpha channel the engine drops the flag, and with it the mask)
				if ( maskMode is "a" or "b" ) m = !img.HasAlpha ? 1 : maskMode == "b" ? 1 - img.Rgba[i + 3] / 255f : img.Rgba[i + 3] / 255f;
				else if ( mask is not null )
				{
					var mi = ((y * mask.Height / img.Height) * mask.Width + x * mask.Width / img.Width) * 4;
					m = maskMode == "n" ? mask.Rgba[mi + 3] / 255f : mask.Rgba[mi] / 255f;
				}
				var b = reflectionOnly ? System.Numerics.Vector3.Zero : new System.Numerics.Vector3( ToLinear( img.Rgba[i] ), ToLinear( img.Rgba[i + 1] ), ToLinear( img.Rgba[i + 2] ) );
				// as in the pixel shader: contrast blends towards the square, saturation away from grey
				var spec = add * m;
				if ( contrast != 0 ) spec = System.Numerics.Vector3.Lerp( spec, spec * spec * squares, contrast );
				if ( saturation != 1 ) spec = System.Numerics.Vector3.Lerp( new( System.Numerics.Vector3.Dot( spec, new( 0.299f, 0.587f, 0.114f ) ) ), spec, saturation );
				rgba[i] = ToGamma( b.X + spec.X );
				rgba[i + 1] = ToGamma( b.Y + spec.Y );
				rgba[i + 2] = ToGamma( b.Z + spec.Z );
				rgba[i + 3] = 255;
			}
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		Vtf.WriteTga( outPath, img.Width, img.Height, rgba, false );
		TexturesWritten++;
		return outRel;

		bool Flag( string k ) => kv.TryGetValue( k, out var v ) && v.Trim() is "1" or "true";
	}

	/// <summary>The texture of a glow (MpPrtGlow) as Source adds it to the picture: its colour times its alpha.</summary>
	public (string Png, int W, int H)? GlowTexture( string? model ) => SpriteTexture( model, true, true );

	readonly Dictionary<string, (string Png, int W, int H)?> sprites = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A sprite's (env_sprite, beams) texture as a PNG s&box loads directly, with the frame size in pixels.
	/// Additive sprites keep full alpha: like Source, their black is what makes them see-through.</summary>
	public (string Png, int W, int H)? SpriteTexture( string? model, bool additive, bool glow = false )
	{
		if ( string.IsNullOrWhiteSpace( model ) ) return null;
		var mat = Regex.Replace( Paths.Norm( model ), @"^materials/", "" );
		mat = Regex.Replace( mat, @"\.(vmt|spr)$", "", RegexOptions.IgnoreCase );
		var key = mat + (glow ? "|g" : additive ? "|a" : "");
		if ( sprites.TryGetValue( key, out var have ) ) return have;
		(string, int, int)? result = null;
		var vmt = LoadVmt( mat );
		var src = vmt is { } v && v.Kv.TryGetValue( "$basetexture", out var bt ) && bt.Length > 0 ? bt : mat;
		var vtf = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( src ), @"^materials/", "" ), ".vtf" );
		var data = content.Read( vtf );
		if ( data is null ) Problems.Add( $"sprite texture not found: {vtf}" );
		else
		{
			try
			{
				var img = Vtf.Decode( data );
				var rgba = img.Rgba;
				if ( additive || !img.HasAlpha )
				{
					rgba = (byte[])rgba.Clone();
					for ( var i = 3; i < rgba.Length; i += 4 )
					{
						if ( glow && img.HasAlpha )
							for ( var c = i - 3; c < i; c++ ) rgba[c] = (byte)((rgba[c] * rgba[i] + 127) / 255);
						rgba[i] = 255;
					}
				}
				var outRel = $"{vtf[..^4]}_sprite{(glow ? "_glow" : additive ? "_add" : "")}.png";
				var outPath = Path.Combine( assetsRoot, outRel );
				Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
				LightmapWriter.WritePngRgba( outPath, img.Width, img.Height, rgba );
				TexturesWritten++;
				result = (outRel, img.Width, img.Height);
			}
			catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException )
			{
				Problems.Add( $"sprite texture {vtf}: {e.Message}" );
			}
		}
		sprites[key] = result;
		return result;
	}

	/// <summary>True when a sprite or particle material adds its colour to what's behind it.</summary>
	public bool IsAdditive( string material ) => LoadVmt( Regex.Replace( Regex.Replace( Paths.Norm( material ), @"^materials/", "" ), @"\.vmt$", "" ) ) is { } v
		&& v.Kv.TryGetValue( "$additive", out var a ) && a.Trim() is not ("" or "0");

	/// <summary>A rope material's texture turned a quarter, so it runs along s&box's lines as it does along Source's ropes, with
	/// its length in pixels, how much light the Cable shader lets through ($minlight to $maxlight) and whether it has holes.</summary>
	public (string Png, int Length, float Light, bool Holes)? RopeTexture( string material )
	{
		var name = Regex.Replace( Regex.Replace( Paths.Norm( material ), @"^materials/", "" ), @"\.vmt$", "" );
		if ( LoadVmt( name ) is not { } vmt || !vmt.Kv.TryGetValue( "$basetexture", out var src ) || LoadVtf( src ) is not { } img )
		{
			Problems.Add( $"rope material not found: {name}" );
			return null;
		}
		var holes = vmt.Kv.TryGetValue( "$alphatest", out var at ) && at.Trim() == "1";
		float Num( string k, float d ) => vmt.Kv.TryGetValue( k, out var v ) && float.TryParse( v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : d;
		var light = vmt.Shader.StartsWith( "cable" ) ? (Num( "$minlight", 0.1f ) + Num( "$maxlight", 0.3f )) / 2 : 1;
		var rgba = new byte[img.Rgba.Length];
		for ( var y = 0; y < img.Height; y++ )
			for ( var x = 0; x < img.Width; x++ )
			{
				Array.Copy( img.Rgba, (y * img.Width + x) * 4, rgba, (x * img.Height + y) * 4, 4 );
				if ( !holes ) rgba[(x * img.Height + y) * 4 + 3] = 255;
			}
		var outRel = $"{Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( src ), @"^materials/", "" ), ".vtf" )[..^4]}_rope.png";
		Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( assetsRoot, outRel ) )! );
		LightmapWriter.WritePngRgba( Path.Combine( assetsRoot, outRel ), img.Height, img.Width, rgba );
		TexturesWritten++;
		return (outRel, img.Height, Math.Clamp( light, 0, 1 ), holes);
	}

	/// <summary>Writes a VTF as .tga under the project's Assets, returns its project path (or null when missing).</summary>
	string? Texture( string source, string suffix, bool normal, bool alphaAsMask )
	{
		var vtf = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( source ), @"^materials/", "" ), ".vtf" );
		var stem = vtf[..^4];
		var outRel = $"{stem}{suffix}{FarName}.tga";
		var outPath = Path.Combine( assetsRoot, outRel );
		if ( FromSameFile( outRel, vtf ) && File.Exists( outPath ) ) return outRel;
		var data = content.Read( vtf );
		if ( data is null ) { Problems.Add( $"texture not found: {vtf}" ); return null; }
		try
		{
			var img = Decoded( data, normal );
			var rgba = img.Rgba;
			if ( alphaAsMask )
			{
				if ( !img.HasAlpha ) return null;
				rgba = (byte[])rgba.Clone();
				for ( var i = 0; i < rgba.Length; i += 4 ) { var a = rgba[i + 3]; rgba[i] = rgba[i + 1] = rgba[i + 2] = a; rgba[i + 3] = 255; }
			}
			else if ( normal && FlipNormalGreen )
			{
				rgba = (byte[])rgba.Clone();
				for ( var i = 0; i < rgba.Length; i += 4 ) { rgba[i + 1] = (byte)(255 - rgba[i + 1]); rgba[i + 3] = 255; }
			}
			Vtf.WriteTga( outPath, img.Width, img.Height, rgba, !normal && !alphaAsMask && img.HasAlpha );
			TexturesWritten++;
			return outRel;
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException )
		{
			Problems.Add( $"texture {vtf}: {e.Message}" );
			return null;
		}
	}

	/// <summary>The six faces of a Source 2D skybox, stitched into one panorama (what s&box's sky shader takes).</summary>
	public string? Sky( string skyName )
	{
		var names = new[] { "rt", "bk", "lf", "ft", "up", "dn" };
		var faces = new SkyStitcher.Face[6];
		for ( var i = 0; i < 6; i++ )
		{
			var vmt = LoadVmt( $"skybox/{skyName}{names[i]}" );
			var src = vmt?.Kv.GetValueOrDefault( "$basetexture" ) ?? $"skybox/{skyName}{names[i]}";
			var vtf = Paths.WithExt( "materials/" + Regex.Replace( Paths.Norm( src ), @"^materials/", "" ), ".vtf" );
			var data = content.Read( vtf );
			if ( data is null ) { Problems.Add( $"sky face not found: {vtf}" ); return null; }
			try { faces[i] = new SkyStitcher.Face( Vtf.Decode( data ), SkyStitcher.ParseTransform( vmt?.Kv.GetValueOrDefault( "$basetexturetransform" ) ) ); }
			catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException ) { Problems.Add( $"sky face {vtf}: {e.Message}" ); return null; }
		}
		return WriteSky( skyName, SkyStitcher.Stitch( faces, out var how ), how );
	}

	/// <summary>GMod's painted sky (env_skypaint): its bottom colour at the horizon turning into its top colour, spread over the
	/// sky box as in the sky textures the game ships for it. Its stars, dusk band and sun aren't drawn.</summary>
	public string PaintedSky( string name, Vector3 top, Vector3 bottom )
	{
		const int w = 1024, h = 512;
		var rgba = new byte[w * h * 4];
		for ( var y = 0; y < h; y++ )
			for ( var x = 0; x < w; x++ )
			{
				var lat = MathF.PI / 2 - (y + 0.5f) / h * MathF.PI; var lon = (x + 0.5f) / w * 2 * MathF.PI;
				var side = MathF.Cos( lat ) * MathF.Max( MathF.Abs( MathF.Cos( lon ) ), MathF.Abs( MathF.Sin( lon ) ) );
				var c = Vector3.Lerp( bottom, top, MathF.Min( 1, MathF.Abs( MathF.Sin( lat ) ) / MathF.Max( side, 1e-4f ) ) );
				byte G( float v ) => (byte)MathF.Round( MathF.Pow( Math.Clamp( v, 0, 1 ), 1 / 2.2f ) * 255 );
				var o = (y * w + x) * 4;
				rgba[o] = G( c.X ); rgba[o + 1] = G( c.Y ); rgba[o + 2] = G( c.Z ); rgba[o + 3] = 255;
			}
		return WriteSky( name, new Vtf.Image( w, h, rgba, false, false, 0 ), "painted by env_skypaint" );
	}

	string WriteSky( string skyName, Vtf.Image sky, string how )
	{
		var texRel = $"materials/skybox/{skyName}_panorama.tga";
		Vtf.WriteTga( Path.Combine( assetsRoot, texRel ), sky.Width, sky.Height, sky.Rgba, false );
		var target = $"materials/skybox/{skyName}.vmat";
		var sb = new StringBuilder();
		sb.AppendLine( $"// Converted Source skybox by MapPorter ({how})" );
		sb.AppendLine( "Layer0" );
		sb.AppendLine( "{" );
		sb.AppendLine( "\tshader \"sky.vfx\"" );
		sb.AppendLine( "\tF_TEXTURE_FORMAT2 1" );
		Line( sb, "SkyTexture", texRel );
		sb.AppendLine( "}" );
		var outPath = Path.Combine( assetsRoot, target );
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		File.WriteAllText( outPath, sb.ToString() );
		return target;
	}
}
