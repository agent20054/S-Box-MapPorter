using System.Globalization;
using System.Text;
namespace MapPorter;

/// <summary>Minimal Valve KeyValues reader (soundscripts, model keyvalues).</summary>
sealed class KvNode
{
	public string Key = "";
	public string? Value;
	public List<KvNode> Children = [];

	public KvNode? Child( string key ) => Children.FirstOrDefault( c => c.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) );
	public string? Get( string key ) => Child( key )?.Value;

	public static KvNode Parse( string text )
	{
		var tokens = Tokens( text ).ToList();
		var pos = 0;
		var root = new KvNode();
		ReadBlock( root, tokens, ref pos );
		return root;
	}

	static void ReadBlock( KvNode parent, List<(string T, bool Q)> t, ref int pos )
	{
		while ( pos < t.Count )
		{
			var (tok, quoted) = t[pos++];
			if ( !quoted && tok == "}" ) return;
			if ( !quoted && tok == "{" ) { var anon = new KvNode(); ReadBlock( anon, t, ref pos ); continue; }
			var node = new KvNode { Key = tok };
			parent.Children.Add( node );
			if ( pos >= t.Count ) return;
			var (next, nq) = t[pos];
			// a conditional like [$X360] after a key or value is skipped
			if ( !nq && next.StartsWith( '[' ) ) { pos++; if ( pos >= t.Count ) return; (next, nq) = t[pos]; }
			if ( !nq && next == "{" ) { pos++; ReadBlock( node, t, ref pos ); }
			else if ( !nq && next == "}" ) { }
			else { node.Value = next; pos++; if ( pos < t.Count && !t[pos].Q && t[pos].T.StartsWith( '[' ) ) pos++; }
		}
	}

	static IEnumerable<(string, bool)> Tokens( string s )
	{
		var i = 0;
		while ( i < s.Length )
		{
			var c = s[i];
			if ( char.IsWhiteSpace( c ) ) { i++; continue; }
			if ( c == '/' && i + 1 < s.Length && s[i + 1] == '/' ) { while ( i < s.Length && s[i] != '\n' ) i++; continue; }
			if ( c == '{' || c == '}' ) { i++; yield return (c.ToString(), false); continue; }
			if ( c == '"' )
			{
				var sb = new StringBuilder(); i++;
				while ( i < s.Length && s[i] != '"' ) { if ( s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '"' ) i++; sb.Append( s[i++] ); }
				i++;
				yield return (sb.ToString(), true);
				continue;
			}
			var st = i;
			while ( i < s.Length && !char.IsWhiteSpace( s[i] ) && s[i] != '{' && s[i] != '}' && s[i] != '"' ) i++;
			yield return (s[st..i], false);
		}
	}
}

/// <summary>Turns Source sound names (soundscript entries or raw .wav paths) into s&box .sound assets.</summary>
sealed class SoundConverter( ScanResult content, string assetsRoot, Action<string> log )
{
	sealed record Entry( List<string> Waves, float Volume, float Pitch, float Decibels );
	Dictionary<string, Entry>? scripts;
	readonly Dictionary<string, string> done = new( StringComparer.OrdinalIgnoreCase );
	public int SoundsWritten;
	public readonly List<string> Problems = [];
	public string MapName = "";

	void LoadScripts()
	{
		scripts = new( StringComparer.OrdinalIgnoreCase );
		var files = new List<string>();
		var manifest = Text( "scripts/game_sounds_manifest.txt" );
		if ( manifest is not null )
			foreach ( var block in KvNode.Parse( manifest ).Children )
				foreach ( var c in block.Children )
					if ( c.Value is not null && c.Key.Contains( "_file", StringComparison.OrdinalIgnoreCase ) ) files.Add( c.Value );
		if ( MapName.Length > 0 ) files.Add( $"maps/{MapName}_level_sounds.txt" );
		foreach ( var f in files )
		{
			var text = Text( f );
			if ( text is null ) continue;
			foreach ( var n in KvNode.Parse( text ).Children )
			{
				if ( n.Children.Count == 0 ) continue;
				var waves = new List<string>();
				if ( n.Get( "wave" ) is { } w ) waves.Add( w );
				if ( n.Child( "rndwave" ) is { } r ) waves.AddRange( r.Children.Where( c => c.Value is not null ).Select( c => c.Value! ) );
				if ( waves.Count == 0 ) continue;
				scripts[n.Key] = new Entry( waves, Volume( n.Get( "volume" ) ), Pitch( n.Get( "pitch" ) ), Level( n.Get( "soundlevel" ) ) );
			}
		}
	}

	string? Text( string path ) { var d = content.Read( path ); return d is null ? null : Encoding.UTF8.GetString( d ); }

	static float Avg( string s, Func<string, float?> named, float def )
	{
		var parts = s.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		var vals = parts.Select( p => named( p ) ?? (float.TryParse( p, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : (float?)null) ).Where( v => v is not null ).Select( v => v!.Value ).ToList();
		return vals.Count > 0 ? vals.Average() : def;
	}
	static float Volume( string? s ) => s is null ? 1 : Avg( s, p => p.Equals( "VOL_NORM", StringComparison.OrdinalIgnoreCase ) ? 1 : null, 1 );
	static float Pitch( string? s ) => (s is null ? 100 : Avg( s, p => p.StartsWith( "PITCH_NORM", StringComparison.OrdinalIgnoreCase ) ? 100 : p.StartsWith( "PITCH_LOW", StringComparison.OrdinalIgnoreCase ) ? 95 : p.StartsWith( "PITCH_HIGH", StringComparison.OrdinalIgnoreCase ) ? 120 : null, 100 )) / 100f;
	static float Level( string? s )
	{
		if ( s is null ) return 75;
		var u = s.Trim().ToUpperInvariant();
		if ( u.StartsWith( "SNDLVL_" ) )
		{
			var digits = new string( u[7..].TakeWhile( char.IsDigit ).ToArray() );
			if ( digits.Length > 0 ) return float.Parse( digits, CultureInfo.InvariantCulture );
			return u switch { "SNDLVL_NONE" => 0, "SNDLVL_IDLE" => 60, "SNDLVL_TALKING" => 60, "SNDLVL_STATIC" => 66, "SNDLVL_NORM" => 75, "SNDLVL_GUNFIRE" => 140, _ => 75 };
		}
		return Avg( s, _ => null, 75 );
	}

	/// <summary>The .sound asset for a soundscript name or a raw wave path, or "" if it can't be found.</summary>
	public string Get( string? name )
	{
		if ( string.IsNullOrWhiteSpace( name ) || name == "0" ) return "";
		if ( done.TryGetValue( name, out var have ) ) return have;
		Entry? entry;
		if ( name.EndsWith( ".wav", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".mp3", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".ogg", StringComparison.OrdinalIgnoreCase ) )
			entry = new Entry( [name], 1, 1, 75 );
		else
		{
			if ( scripts is null ) LoadScripts();
			scripts!.TryGetValue( name, out entry );
		}
		if ( entry is null ) { Problems.Add( $"sound '{name}' is not in any sound script" ); return done[name] = ""; }

		var files = new List<string>();
		foreach ( var wave in entry.Waves )
		{
			var w = Paths.Norm( wave.TrimStart( '*', '#', '@', '>', '<', '^', ')', '}', '(', '$', '&', '~', '`', '+', '%', '?' ) );
			if ( w.StartsWith( '!' ) ) continue; // sentences
			var src = "sound/" + w;
			var data = content.Read( src );
			if ( data is null ) { Problems.Add( $"sound file {src} not found" ); continue; }
			var rel = "sounds/" + w.ToLowerInvariant();
			var outPath = Path.Combine( assetsRoot, rel );
			if ( !File.Exists( outPath ) )
			{
				Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
				File.WriteAllBytes( outPath, data );
			}
			if ( rel.EndsWith( ".wav" ) && data.Length > 22 && BitConverter.ToUInt16( data, 20 ) is var fmt && fmt != 1 && fmt != 3 )
				Problems.Add( $"{src} uses wave format {fmt} (s&box may not import it)" );
			files.Add( Path.ChangeExtension( rel, ".vsnd" ) );
		}
		if ( files.Count == 0 ) return done[name] = "";

		var safe = new string( name.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) || c == '_' || c == '-' ? c : '_' ).ToArray() );
		var soundRel = $"sounds/mapporter/{safe}.sound";
		var distance = MathF.Round( Math.Clamp( 2500f * MathF.Pow( 2, (entry.Decibels - 75) / 10f ), 300, 20000 ) );
		var json = new System.Text.Json.Nodes.JsonObject
		{
			["UI"] = false,
			["Volume"] = entry.Volume.ToString( "0.###", CultureInfo.InvariantCulture ),
			["Pitch"] = entry.Pitch.ToString( "0.###", CultureInfo.InvariantCulture ),
			["Decibels"] = (int)MathF.Round( entry.Decibels <= 0 ? 75 : entry.Decibels ),
			["SelectionMode"] = "Random",
			["Sounds"] = new System.Text.Json.Nodes.JsonArray( files.Select( f => (System.Text.Json.Nodes.JsonNode)f ).ToArray() ),
			["Occlusion"] = true,
			["AirAbsorption"] = true,
			["Transmission"] = true,
			["OcclusionRadius"] = 64,
			["DistanceAttenuation"] = true,
			["Distance"] = distance,
			["__version"] = 1,
		};
		var soundPath = Path.Combine( assetsRoot, soundRel );
		Directory.CreateDirectory( Path.GetDirectoryName( soundPath )! );
		var text = json.ToJsonString( new System.Text.Json.JsonSerializerOptions { WriteIndented = true } );
		if ( !File.Exists( soundPath ) || File.ReadAllText( soundPath ) != text ) { File.WriteAllText( soundPath, text ); SoundsWritten++; }
		return done[name] = soundRel;
	}

	/// <summary>Sounds a prop door uses: entity overrides first, then the model's door_options keyvalues.</summary>
	public (string Move, string Open, string Close, string Locked) DoorSounds( string mdlPath, int skin, Func<string, string?> key )
	{
		string? move = null, open = null, close = null, locked = null;
		var mdl = content.Read( mdlPath );
		if ( mdl is not null && mdl.Length > 320 )
		{
			int kvAt = BitConverter.ToInt32( mdl, 312 ), kvLen = BitConverter.ToInt32( mdl, 316 );
			if ( kvAt > 0 && kvLen > 0 && kvAt + kvLen <= mdl.Length )
			{
				var kv = KvNode.Parse( Encoding.UTF8.GetString( mdl, kvAt, kvLen ) );
				var opts = kv.Children.Select( c => c.Child( "door_options" ) ?? (c.Key.Equals( "door_options", StringComparison.OrdinalIgnoreCase ) ? c : null) ).FirstOrDefault( c => c is not null );
				foreach ( var block in new[] { opts?.Child( "defaults" ), opts?.Child( $"skin{skin}" ) } )
				{
					if ( block is null ) continue;
					move = block.Get( "move" ) ?? move; open = block.Get( "open" ) ?? open;
					close = block.Get( "close" ) ?? close; locked = block.Get( "locked" ) ?? locked;
				}
			}
		}
		move = key( "soundmoveoverride" ) is { Length: > 0 } m ? m : move;
		open = key( "soundopenoverride" ) is { Length: > 0 } o ? o : open;
		close = key( "soundcloseoverride" ) is { Length: > 0 } c2 ? c2 : close;
		locked = key( "soundlockedoverride" ) is { Length: > 0 } l ? l : locked;
		return (Get( move ), Get( open ), Get( close ), Get( locked ));
	}

	// ---- soundscapes (env_soundscape): Source's soundscape scripts as s&box .sndscape assets
	Dictionary<string, KvNode>? scapes;
	readonly Dictionary<string, string> scapesDone = new( StringComparer.OrdinalIgnoreCase );
	public int ScapesWritten;

	void LoadScapes()
	{
		scapes = new( StringComparer.OrdinalIgnoreCase );
		var files = new List<string>();
		var manifest = Text( "scripts/soundscapes_manifest.txt" );
		if ( manifest is not null )
			foreach ( var block in KvNode.Parse( manifest ).Children )
				foreach ( var c in block.Children )
					if ( c.Value is not null && c.Key.Equals( "file", StringComparison.OrdinalIgnoreCase ) ) files.Add( c.Value );
		if ( MapName.Length > 0 ) files.Add( $"scripts/soundscapes_{MapName}.txt" );
		foreach ( var f in files.Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			var text = Text( f );
			if ( text is null ) continue;
			foreach ( var n in KvNode.Parse( text ).Children ) if ( n.Children.Count > 0 ) scapes[n.Key] = n;
		}
	}

	/// <summary>A wave as an s&box sound file path (.vsnd), copying the wave into the project.</summary>
	string? Wave( string wave )
	{
		var w = Paths.Norm( wave.TrimStart( '*', '#', '@', '>', '<', '^', ')', '}', '(', '$', '&', '~', '`', '+', '%', '?' ) );
		if ( w.StartsWith( '!' ) ) return null;
		var src = "sound/" + w;
		var data = content.Read( src );
		if ( data is null ) { Problems.Add( $"sound file {src} not found" ); return null; }
		var rel = "sounds/" + w.ToLowerInvariant();
		var outPath = Path.Combine( assetsRoot, rel );
		if ( !File.Exists( outPath ) ) { Directory.CreateDirectory( Path.GetDirectoryName( outPath )! ); File.WriteAllBytes( outPath, data ); }
		return Path.ChangeExtension( rel, ".vsnd" );
	}

	static string Range( float a, float b ) => a == b
		? $"{a.ToString( "0.00", CultureInfo.InvariantCulture )},1.00,0"
		: $"{a.ToString( "0.00", CultureInfo.InvariantCulture )},{b.ToString( "0.00", CultureInfo.InvariantCulture )},1";

	static (float, float) Pair( string? s, float def )
	{
		if ( s is null ) return (def, def);
		var p = s.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
			.Select( x => float.TryParse( x, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : def ).ToArray();
		return p.Length == 0 ? (def, def) : p.Length == 1 ? (p[0], p[0]) : (p[0], p[1]);
	}

	void Collect( KvNode scape, float vol, System.Text.Json.Nodes.JsonArray loops, System.Text.Json.Nodes.JsonArray stings, string safe, int depth )
	{
		if ( depth > 4 ) return;
		foreach ( var c in scape.Children )
		{
			var key = c.Key.ToLowerInvariant();
			if ( key == "playlooping" )
			{
				var (v, _) = Pair( c.Get( "volume" ), 1 );
				if ( c.Get( "wave" ) is not { } wave || Wave( wave ) is not { } f ) continue;
				loops.Add( new System.Text.Json.Nodes.JsonObject { ["Volume"] = Range( v * vol, v * vol ), ["SoundFile"] = f } );
			}
			else if ( key == "playrandom" )
			{
				var waves = new List<string>();
				if ( c.Get( "wave" ) is { } w1 ) waves.Add( w1 );
				if ( c.Child( "rndwave" ) is { } r ) waves.AddRange( r.Children.Where( x => x.Value is not null ).Select( x => x.Value! ) );
				var files = waves.Select( Wave ).Where( x => x is not null ).Select( x => x! ).ToList();
				if ( files.Count == 0 ) continue;
				var (t0, t1) = Pair( c.Get( "time" ), 10 );
				var (v0, v1) = Pair( c.Get( "volume" ), 1 );
				var (p0, p1) = Pair( c.Get( "pitch" ), 100 );
				var ev = $"sounds/mapporter/soundscapes/{safe}_{stings.Count}.sound";
				var json = new System.Text.Json.Nodes.JsonObject
				{
					["UI"] = false,
					["Volume"] = (vol * (v0 + v1) / 2).ToString( "0.###", CultureInfo.InvariantCulture ),
					["Pitch"] = ((p0 + p1) / 200f).ToString( "0.###", CultureInfo.InvariantCulture ),
					["Decibels"] = 70,
					["SelectionMode"] = "Random",
					["Sounds"] = new System.Text.Json.Nodes.JsonArray( files.Select( f => (System.Text.Json.Nodes.JsonNode)f ).ToArray() ),
					["Occlusion"] = false,
					["DistanceAttenuation"] = true,
					["Distance"] = 2000,
					["__version"] = 1,
				};
				var path = Path.Combine( assetsRoot, ev );
				Directory.CreateDirectory( Path.GetDirectoryName( path )! );
				File.WriteAllText( path, json.ToJsonString( new System.Text.Json.JsonSerializerOptions { WriteIndented = true } ) );
				stings.Add( new System.Text.Json.Nodes.JsonObject { ["InstanceCount"] = 1, ["RepeatTime"] = Range( t0, t1 ), ["SoundFile"] = ev, ["Distance"] = Range( 100, 400 ) } );
			}
			else if ( key == "playsoundscape" && c.Get( "name" ) is { } sub && scapes!.TryGetValue( sub, out var subNode ) )
			{
				var (v, _) = Pair( c.Get( "volume" ), 1 );
				Collect( subNode, vol * v, loops, stings, safe + "_s", depth + 1 );
			}
		}
	}

	/// <summary>The .sndscape asset for a Source soundscape name, or "" if the map's scripts don't have it.</summary>
	public string Soundscape( string? name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) return "";
		if ( scapesDone.TryGetValue( name, out var have ) ) return have;
		if ( scapes is null ) LoadScapes();
		// "Nothing" is Source's silent soundscape
		if ( !scapes!.TryGetValue( name, out var node ) && !name.Equals( "Nothing", StringComparison.OrdinalIgnoreCase ) ) { Problems.Add( $"soundscape '{name}' is not in any soundscape script" ); return scapesDone[name] = ""; }
		var safe = new string( name.ToLowerInvariant().Select( c => char.IsLetterOrDigit( c ) || c == '_' || c == '-' ? c : '_' ).ToArray() );
		var loops = new System.Text.Json.Nodes.JsonArray(); var stings = new System.Text.Json.Nodes.JsonArray();
		if ( node is not null ) Collect( node, 1, loops, stings, safe, 0 );
		var json = new System.Text.Json.Nodes.JsonObject { ["MasterVolume"] = Range( 1, 1 ), ["LoopedSounds"] = loops, ["StingSounds"] = stings };
		var rel = $"sounds/mapporter/soundscapes/{safe}.sndscape";
		var outPath = Path.Combine( assetsRoot, rel );
		Directory.CreateDirectory( Path.GetDirectoryName( outPath )! );
		var text = json.ToJsonString( new System.Text.Json.JsonSerializerOptions { WriteIndented = true } );
		if ( !File.Exists( outPath ) || File.ReadAllText( outPath ) != text ) { File.WriteAllText( outPath, text ); ScapesWritten++; }
		return scapesDone[name] = rel;
	}
}
