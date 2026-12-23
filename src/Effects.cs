using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MapPorter;

/// <summary>Source's ropes (keyframe_rope, move_rope): the client's own rope simulation, run until the rope hangs still.</summary>
static class RopeShape
{
	/// <summary>The points of a settled rope, with the engine's two Catmull-Rom points between nodes.</summary>
	/// <param name="type">The entity's Type: 0 has 10 nodes, 1 has 4, 2 is a straight line</param>
	public static List<Vector3> Settle( Vector3 start, Vector3 end, float slack, int type, bool dangling )
	{
		var n = type == 0 ? 10 : type == 1 ? 4 : 2;
		var pos = new Vector3[n]; var prev = new Vector3[n];
		for ( var i = 0; i < n; i++ ) pos[i] = prev[i] = Vector3.Lerp( start, end, i / (n - 1f) );
		// C_RopeKeyframe::RecomputeSprings, with ROPESLACK_FUDGEFACTOR -100
		var spring = MathF.Max( 0, ((int)Vector3.Distance( start, end ) + slack - 100) / (n - 1) );
		const float step = 1 / 50f, damp = 0.98f;
		var fall = new Vector3( 0, 0, -1500 ) * (step * step * 0.5f);
		if ( n > 2 || dangling )
			for ( var t = 0; t < 1500; t++ )
			{
				for ( var i = 0; i < n; i++ )
				{
					var was = pos[i];
					pos[i] += (pos[i] - prev[i]) * damp + fall;
					prev[i] = was;
				}
				for ( var it = 0; it < 3; it++ )
				{
					for ( var i = 0; i + 1 < n; i++ )
					{
						var to = pos[i] - pos[i + 1];
						var len = to.Length();
						if ( len <= spring || len < 1e-5f ) continue;
						to *= 1 - spring / len;
						pos[i] -= to * 0.5f; pos[i + 1] += to * 0.5f;
					}
					pos[0] = start;
					if ( !dangling ) pos[n - 1] = end;
				}
			}
		if ( n == 2 ) return [pos[0], pos[1]];
		var pts = new List<Vector3>();
		for ( var i = 0; i + 1 < n; i++ )
		{
			var a = pos[Math.Max( 0, i - 1 )]; var b = pos[i]; var c = pos[i + 1]; var d = pos[Math.Min( n - 1, i + 2 )];
			for ( var s = 0; s < 3; s++ )
			{
				var t = s / 3f;
				pts.Add( 0.5f * (2 * b + (c - a) * t + (2 * a - 5 * b + 4 * c - d) * t * t + (3 * b - a - 3 * c + d) * t * t * t) );
			}
		}
		pts.Add( pos[n - 1] );
		return pts;
	}
}

/// <summary>Source's particle systems (.pcf), as far as s&box's particle effect can play them.</summary>
sealed class ParticleSystems
{
	public sealed class Element
	{
		public string Type = "", Name = "";
		public readonly Dictionary<string, object> Attr = new( StringComparer.OrdinalIgnoreCase );
		public float F( string k, float d ) => Attr.TryGetValue( k, out var v ) ? v is float f ? f : v is int i ? i : d : d;
		public Vector3 V( string k, Vector3 d ) => Attr.TryGetValue( k, out var v ) && v is Vector3 x ? x : d;
		public Vector4 C( string k, Vector4 d ) => Attr.TryGetValue( k, out var v ) && v is Vector4 x ? x : d;
		public string S( string k ) => Attr.TryGetValue( k, out var v ) && v is string s ? s : "";
		public IEnumerable<Element> List( string k ) => Attr.TryGetValue( k, out var v ) && v is List<Element> l ? l : [];
	}

	readonly Dictionary<string, Element> systems = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The systems of the map's own particle files and the ones the game always loads.</summary>
	public ParticleSystems( ScanResult scan, string map, List<string> problems )
	{
		foreach ( var manifest in new[] { $"maps/{map}_particles.txt", $"particles/{map}_manifest.txt", "particles/particles_manifest.txt" } )
		{
			if ( scan.Read( manifest ) is not { } text ) continue;
			foreach ( Match m in Regex.Matches( Encoding.UTF8.GetString( text ), "\"file\"\\s+\"!?([^\"]+)\"", RegexOptions.IgnoreCase ) )
			{
				var path = Paths.Norm( m.Groups[1].Value );
				if ( scan.Read( path ) is not { } data ) continue;
				try { foreach ( var s in Read( data ) ) systems.TryAdd( s.Name, s ); }
				catch ( Exception e ) when ( e is InvalidDataException or ArgumentException or IndexOutOfRangeException ) { problems.Add( $"particle file {path}: {e.Message}" ); }
			}
		}
	}

	public Element? Find( string name ) => systems.GetValueOrDefault( name );

	/// <summary>Reads a binary DMX file's particle system definitions.</summary>
	static IEnumerable<Element> Read( byte[] b )
	{
		var o = Array.IndexOf( b, (byte)'\n' ) + 2;
		var header = Encoding.ASCII.GetString( b, 0, Math.Max( 0, o - 2 ) );
		var hm = Regex.Match( header, @"encoding binary (\d+)" );
		if ( !hm.Success || int.Parse( hm.Groups[1].Value ) is not (2 or 3) ) throw new InvalidDataException( "unknown kind of particle file" );
		int I() { var v = BitConverter.ToInt32( b, o ); o += 4; return v; }
		int W() { var v = BitConverter.ToUInt16( b, o ); o += 2; return v; }
		float R() { var v = BitConverter.ToSingle( b, o ); o += 4; return v; }
		string S() { var e = Array.IndexOf( b, (byte)0, o ); var s = Encoding.UTF8.GetString( b, o, e - o ); o = e + 1; return s; }
		var names = new string[W()];
		for ( var i = 0; i < names.Length; i++ ) names[i] = S();
		var els = new Element[I()];
		for ( var i = 0; i < els.Length; i++ ) { els[i] = new Element { Type = names[W()], Name = S() }; o += 16; }
		object Value( int t )
		{
			switch ( t )
			{
				case 1: { var i = I(); return i >= 0 && i < els.Length ? els[i] : ""; }
				case 2: return I();
				case 3: return R();
				case 4: return (int)b[o++];
				case 5: return S();
				case 6: { var n = I(); o += n; return ""; }
				case 7: return I();
				case 8: { var c = new Vector4( b[o], b[o + 1], b[o + 2], b[o + 3] ) / 255f; o += 4; return c; }
				case 9: { var v = new Vector3( R(), R(), 0 ); return v; }
				case 10 or 12: { var x = R(); var y = R(); return new Vector3( x, y, R() ); }
				case 11 or 13: { var x = R(); var y = R(); var z = R(); return new Vector4( x, y, z, R() ); }
				case 14: o += 64; return "";
				default: throw new InvalidDataException( $"unknown value type {t}" );
			}
		}
		foreach ( var e in els )
			for ( var n = I(); n > 0; n-- )
			{
				var key = names[W()]; int t = b[o++];
				if ( t < 15 ) { e.Attr[key] = Value( t ); continue; }
				var list = new List<object>();
				for ( var c = I(); c > 0; c-- ) list.Add( Value( t - 14 ) );
				e.Attr[key] = t == 15 ? list.OfType<Element>().ToList() : list;
			}
		return els.Where( e => e.Type == "DmeParticleSystemDefinition" ).ToList();
	}

	static string F( float v ) => v.ToString( "0.######", CultureInfo.InvariantCulture );
	static JsonNode Num( float a ) => JsonValue.Create( a );
	static JsonNode Range( float a, float b ) => a == b ? Num( a ) : new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Seed", ["Constants"] = $"{F( a )},{F( b )},0,0" };
	/// <summary>A value over the particle's life, in straight lines between samples.</summary>
	static JsonNode Curve( Func<float, float> f )
	{
		const int n = 16;
		var ys = Enumerable.Range( 0, n + 1 ).Select( i => f( i / (float)n ) ).ToArray();
		if ( ys.Max() - ys.Min() < 1e-4f ) return Num( ys[0] );
		var max = MathF.Max( ys.Max(), 1e-3f );
		var frames = new JsonArray();
		for ( var i = 0; i <= n; i++ ) frames.Add( new JsonObject { ["x"] = i / (float)n, ["y"] = ys[i] / max, ["in"] = 0, ["out"] = 0, ["mode"] = "Linear" } );
		return new JsonObject { ["Type"] = "Curve", ["Evaluation"] = "Life", ["CurveA"] = new JsonObject { ["rangey"] = $"0,{F( max )}", ["frames"] = frames } };
	}
	static float Smooth( float t ) { t = Math.Clamp( t, 0, 1 ); return t * t * (3 - 2 * t); }

	public sealed record Effect( JsonObject ParticleEffect, JsonObject Emitter, JsonObject Sprite, Vector3 Offset, float DrawDistance, List<string> LeftOut );

	/// <summary>One system as s&box components, or null when it has nothing s&box could draw (no sprites or no emitter).</summary>
	public static Effect? Convert( Element s, MaterialConverter mats, Func<string, JsonObject> spriteJson, Func<string, (string, JsonNode?)[], JsonObject> component )
	{
		var render = s.List( "renderers" ).FirstOrDefault( r => r.S( "functionName" ) == "render_animated_sprites" );
		var emit = s.List( "emitters" ).FirstOrDefault( e => e.S( "functionName" ) is "emit_continuously" or "emit_instantaneously" );
		var material = s.S( "material" );
		if ( render is null || emit is null || material.Length == 0 ) return null;
		var additive = mats.IsAdditive( material );
		if ( mats.SpriteTexture( material, additive ) is not { } tex ) return null;

		var leftOut = new List<string>();
		foreach ( var l in new[] { "renderers", "emitters" } ) leftOut.AddRange( s.List( l ).Where( e => e != render && e != emit ).Select( e => e.S( "functionName" ) ) );
		if ( s.List( "children" ).Any() ) leftOut.Add( "child systems" );

		// what each particle starts with
		var baseRadius = s.F( "radius", 5 );
		(float Min, float Max) radius = (baseRadius, baseRadius), life = (1, 1), roll = (s.F( "rotation", 0 ), s.F( "rotation", 0 )), alpha = (1, 1);
		var c1 = s.C( "color", Vector4.One ); var c2 = c1;
		Vector3 offset = Vector3.Zero, size = Vector3.Zero, vmin = Vector3.Zero, vmax = Vector3.Zero; var speed = 0f; var sphere = 0f;
		foreach ( var i in s.List( "initializers" ) )
			switch ( i.S( "functionName" ) )
			{
				case "Position Within Box Random":
				{
					Vector3 a = i.V( "min", Vector3.Zero ), b = i.V( "max", Vector3.Zero );
					offset = (a + b) / 2; size = Vector3.Abs( b - a );
					break;
				}
				case "Position Within Sphere Random":
					sphere = i.F( "distance_max", 0 );
					vmin += i.V( "speed_in_local_coordinate_system_min", Vector3.Zero ); vmax += i.V( "speed_in_local_coordinate_system_max", Vector3.Zero );
					speed += i.F( "speed_max", 0 );
					break;
				case "Radius Random": radius = (i.F( "radius_min", 1 ), i.F( "radius_max", 1 )); break;
				case "Lifetime Random": life = (i.F( "lifetime_min", 0 ), i.F( "lifetime_max", 0 )); break;
				case "Alpha Random": alpha = (i.F( "alpha_min", 255 ) / 255, i.F( "alpha_max", 255 ) / 255); break;
				case "Rotation Random":
				{
					var ro = i.F( "rotation_initial", 0 );
					roll = (ro + i.F( "rotation_offset_min", 0 ), ro + i.F( "rotation_offset_max", 360 ));
					break;
				}
				case "Color Random": c1 = i.C( "color1", Vector4.One ); c2 = i.C( "color2", Vector4.One ); break;
				case "Velocity Random":
					vmin += i.V( "speed_in_local_coordinate_system_min", Vector3.Zero ); vmax += i.V( "speed_in_local_coordinate_system_max", Vector3.Zero );
					speed += i.F( "random_speed_max", 0 );
					break;
				default: leftOut.Add( i.S( "functionName" ) ); break;
			}

		// what changes over its life, in the order the system runs them (each fade sets the alpha afresh)
		var accel = Vector3.Zero; var spin = 0f; var fades = new List<Func<float, float?>>(); Func<float, float> grow = _ => 1;
		var meanLife = MathF.Max( 0.01f, (life.Min + life.Max) / 2 );
		foreach ( var op in s.List( "operators" ) )
			switch ( op.S( "functionName" ) )
			{
				case "Movement Basic": accel += op.V( "gravity", Vector3.Zero ); break;
				case "Lifespan Decay": case "Movement Lock to Control Point": break;
				case "Rotation Spin Roll": spin = op.F( "spin_rate_degrees", 0 ); break;
				case "Alpha Fade and Decay":
				{
					float a0 = op.F( "start_alpha", 1 ), a1 = op.F( "end_alpha", 0 ), i0 = op.F( "start_fade_in_time", 0 ), i1 = op.F( "end_fade_in_time", 0.5f ), o0 = op.F( "start_fade_out_time", 0.5f ), o1 = op.F( "end_fade_out_time", 1 );
					fades.Add( t => t < i0 ? null : t < i1 ? Smooth( (t - i0) / MathF.Max( 1e-4f, i1 - i0 ) ) * a0 : t >= o0 ? a0 + (a1 - a0) * Smooth( (t - o0) / MathF.Max( 1e-4f, o1 - o0 ) ) : a0 );
					break;
				}
				case "Alpha Fade In Random":
				{
					var ft = (op.F( "fade in time min", 0.25f ) + op.F( "fade in time max", 0.25f )) / 2 / (op.F( "proportional 0/1", 1 ) != 0 ? 1 : meanLife);
					fades.Add( t => t < ft ? Smooth( t / ft ) : null );
					break;
				}
				case "Alpha Fade Out Random":
				{
					var ft = (op.F( "fade out time min", 0.25f ) + op.F( "fade out time max", 0.25f )) / 2 / (op.F( "proportional 0/1", 1 ) != 0 ? 1 : meanLife);
					fades.Add( t => t > 1 - ft ? Smooth( (1 - t) / MathF.Max( 1e-4f, ft ) ) : null );
					break;
				}
				case "Radius Scale":
				{
					float r0 = op.F( "radius_start_scale", 1 ), r1 = op.F( "radius_end_scale", 1 ), t0 = op.F( "start_time", 0 ), t1 = op.F( "end_time", 1 ); var ease = op.F( "ease_in_and_out", 0 ) != 0;
					grow = t => { var k = Math.Clamp( (t - t0) / MathF.Max( 1e-4f, t1 - t0 ), 0, 1 ); return r0 + (r1 - r0) * (ease ? Smooth( k ) : k); };
					break;
				}
				default: leftOut.Add( op.S( "functionName" ) ); break;
			}
		// a random push every step averages out to a steady one
		foreach ( var fo in s.List( "forces" ) )
			if ( fo.S( "functionName" ) == "random force" ) accel += (fo.V( "min force", Vector3.Zero ) + fo.V( "max force", Vector3.Zero )) / 2;
			else leftOut.Add( fo.S( "functionName" ) );
		var hit = s.List( "constraints" ).FirstOrDefault( c => c.S( "functionName" ) == "Collision via traces" );
		leftOut.AddRange( s.List( "constraints" ).Where( c => c != hit ).Select( c => c.S( "functionName" ) ) );

		float Alpha( float t ) { var a = 1f; foreach ( var fd in fades ) if ( fd( t ) is { } v ) a = v; return a * (alpha.Min + alpha.Max) / 2; }
		string Col( Vector4 c ) => $"{F( c.X )},{F( c.Y )},{F( c.Z )},1";
		var effect = component( "Sandbox.ParticleEffect",
		[
			("__version", 3), ("MaxParticles", (int)s.F( "max_particles", 1000 )), ("Lifetime", Range( life.Min, life.Max )),
			("InitialVelocity", new JsonObject { ["X"] = Range( vmin.X, vmax.X ), ["Y"] = Range( vmin.Y, vmax.Y ), ["Z"] = Range( vmin.Z, vmax.Z ) }), ("StartVelocity", Num( speed )),
			("ApplyRotation", true), ("InitialRoll", Range( roll.Min, roll.Max )), ("AngularVelocity", new JsonObject { ["X"] = 0, ["Y"] = 0, ["Z"] = Num( spin ) }),
			("ApplyColor", true), ("ApplyAlpha", true), ("Alpha", Curve( Alpha )), ("Tint", "1,1,1,1"),
			("Gradient", c1 == c2 ? Col( c1 ) : new JsonObject { ["Type"] = "Range", ["Evaluation"] = "Particle", ["ConstantA"] = Col( c1 ), ["ConstantB"] = Col( c2 ) }),
			// Source's radius reaches from the middle to the edge, s&box's size across
			("ApplyShape", true), ("InitialScale", Range( radius.Min * 2, radius.Max * 2 )), ("Scale", Curve( grow )),
			("Force", accel != Vector3.Zero), ("ForceDirection", $"{F( accel.X )},{F( accel.Y )},{F( accel.Z )}"), ("ForceScale", 1), ("ForceSpace", "World"),
			("Collision", hit is not null), ("CollisionRadius", 1), ("DieOnCollisionChance", hit is not null && hit.F( "kill particle on collision", 0 ) != 0 ? 1 : 0),
			("Bounce", hit?.F( "amount of bounce", 0 ) ?? 0), ("Friction", hit is null ? 0 : 1 - Math.Clamp( hit.F( "amount of slide", 0 ), 0, 1 ))
		] );
		var burst = emit.S( "functionName" ) == "emit_instantaneously";
		var duration = burst ? 1 : emit.F( "emission_duration", 0 );
		var emitter = component( sphere > 0 ? "Sandbox.ParticleSphereEmitter" : "Sandbox.ParticleBoxEmitter",
		[
			("Loop", !burst && duration <= 0), ("Duration", duration > 0 ? duration : 10), ("Delay", emit.F( "emission_start_time", 0 )),
			("Burst", burst ? emit.F( "num_to_emit", 100 ) : s.F( "initial_particles", 0 )), ("Rate", burst ? 0 : emit.F( "emission_rate", 100 )),
			sphere > 0 ? ("Radius", sphere) : ("Size", $"{F( size.X )},{F( size.Y )},{F( size.Z )}")
		] );
		var sprite = component( "Sandbox.ParticleSpriteRenderer", [("__version", 2), ("Sprite", spriteJson( tex.Png )), ("Scale", 1), ("Additive", additive), ("Lighting", false), ("Shadows", false), ("Opaque", false), ("FogStrength", 1), ("SortMode", "ByDistance")] );
		return new( effect, emitter, sprite, offset, s.F( "maximum draw distance", 0 ), leftOut.Where( x => x.Length > 0 ).Distinct().ToList() );
	}
}

/// <summary>lua_run runs GMod Lua, which s&box can't. What maps mostly do with it is send inputs to other entities, so those
/// are read out of the code and become ordinary outputs of the entity that calls it.</summary>
static class LuaInputs
{
	public static int Resolve( List<Dictionary<string, List<string>>> ents, Func<string, string?> file )
	{
		static string? K( Dictionary<string, List<string>> e, string k ) => e.FirstOrDefault( x => x.Key.Equals( k, StringComparison.OrdinalIgnoreCase ) ).Value is { Count: > 0 } v ? v[0] : null;
		var runs = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e in ents )
			if ( K( e, "classname" ) == "lua_run" && K( e, "targetname" ) is { Length: > 0 } n ) runs[n] = K( e, "Code" ) ?? "";
		if ( runs.Count == 0 ) return 0;
		var resolved = 0;
		foreach ( var e in ents )
			foreach ( var key in e.Keys.Where( k => k.StartsWith( "On", StringComparison.OrdinalIgnoreCase ) ).ToList() )
			{
				var made = new List<string>();
				foreach ( var line in e[key] )
				{
					var sep = line.Contains( '\u001b' ) ? '\u001b' : ',';
					var p = line.Split( sep );
					if ( p.Length < 4 || !runs.TryGetValue( p[0].Trim(), out var code ) || p[1].Trim().ToLowerInvariant() is not ("runcode" or "runpassedcode") ) { made.Add( line ); continue; }
					if ( p[1].Trim().Equals( "RunPassedCode", StringComparison.OrdinalIgnoreCase ) ) code = string.Join( sep, p[2..^2] );
					var found = Inputs( Expand( code, file, 0 ), K( e, "targetname" ) ?? "" );
					if ( found.Count == 0 ) { made.Add( line ); continue; }
					var wait = float.TryParse( p[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var d ) ? d : 0;
					foreach ( var (t, i, a, w) in found ) made.Add( string.Join( '\u001b', t, i, a, (wait + w).ToString( CultureInfo.InvariantCulture ), p[^1] ) );
					resolved++;
				}
				e[key] = made;
			}
		return resolved;
	}

	static string Expand( string code, Func<string, string?> file, int depth )
	{
		code = Regex.Replace( Regex.Replace( code, @"--\[(=*)\[.*?\]\1\]", " ", RegexOptions.Singleline ), @"--[^\n]*", " " );
		return depth > 4 ? code : Regex.Replace( code, @"include\s*\(\s*[""']([^""']+)[""']\s*\)", m => file( m.Groups[1].Value ) is { } t ? " " + Expand( t, file, depth + 1 ) + " " : m.Value );
	}

	/// <summary>The Fire calls on entities found by name that run when this entity is the caller. Conditions on anything else
	/// (admin only, already on) are not kept.</summary>
	static List<(string Target, string Input, string Param, float Delay)> Inputs( string code, string caller )
	{
		var outs = new List<(string, string, string, float)>();
		var named = new Dictionary<string, string>();
		var blocks = new Stack<bool>(); // whether each open block runs for this caller
		var elses = new Stack<bool>();  // whether its other branches do
		bool Runs() => blocks.All( b => b );
		const string str = @"[""']([^""']*)[""']";
		var token = new Regex( @$"(?<find>(\w+)\s*=\s*ents\.FindByName\s*\(\s*{str}\s*\))|(?<fire>(\w+)\s*(?:\[[^\]]*\])?\s*:\s*Fire\s*\(\s*{str}([^)]*)\))|(?<direct>ents\.FindByName\s*\(\s*{str}\s*\)\s*\[[^\]]*\]\s*:\s*Fire\s*\(\s*{str}([^)]*)\))"
			+ @"|\b(?<if>(?:else)?if)\b(?<cond>.*?)\bthen\b|\b(?<else>else)\b|\b(?<open>do|function|repeat)\b|\b(?<end>end|until)\b|""[^""\n]*""|'[^'\n]*'", RegexOptions.Singleline );
		foreach ( Match m in token.Matches( code ) )
		{
			if ( m.Groups["if"].Success )
			{
				var names = Regex.Matches( m.Groups["cond"].Value, $@"CALLER\s*:\s*GetName\s*\(\s*\)\s*==\s*{str}" ).Select( x => x.Groups[1].Value ).ToList();
				var mine = names.Count == 0 || names.Contains( caller, StringComparer.OrdinalIgnoreCase );
				var other = !(names.Count > 0 && mine);
				if ( m.Groups["if"].Value == "elseif" && blocks.Count > 0 ) { blocks.Pop(); var o = elses.Pop(); blocks.Push( o && mine ); elses.Push( o && other ); }
				else { blocks.Push( mine ); elses.Push( other ); }
			}
			else if ( m.Groups["else"].Success ) { if ( blocks.Count > 0 ) { blocks.Pop(); blocks.Push( elses.Peek() ); } }
			else if ( m.Groups["open"].Success ) { blocks.Push( true ); elses.Push( true ); }
			else if ( m.Groups["end"].Success ) { if ( blocks.Count > 0 ) { blocks.Pop(); elses.Pop(); } }
			else if ( m.Groups["find"].Success ) { var g = Regex.Match( m.Value, @$"(\w+)\s*=.*?{str}", RegexOptions.Singleline ); named[g.Groups[1].Value] = g.Groups[2].Value; }
			else if ( m.Groups["fire"].Success && Runs() )
			{
				var g = Regex.Match( m.Value, @$"^(\w+).*?Fire\s*\(\s*{str}([^)]*)", RegexOptions.Singleline );
				if ( named.TryGetValue( g.Groups[1].Value, out var t ) ) Add( t, g.Groups[2].Value, g.Groups[3].Value );
			}
			else if ( m.Groups["direct"].Success && Runs() )
			{
				var g = Regex.Match( m.Value, @$"FindByName\s*\(\s*{str}.*?Fire\s*\(\s*{str}([^)]*)", RegexOptions.Singleline );
				Add( g.Groups[1].Value, g.Groups[2].Value, g.Groups[3].Value );
			}
		}
		return outs;

		void Add( string target, string input, string rest )
		{
			var a = rest.Split( ',' ).Skip( 1 ).Select( x => x.Trim().Trim( '"', '\'' ) ).ToArray();
			var e = (target, input, a.Length > 0 ? a[0] : "", a.Length > 1 && float.TryParse( a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d ) ? d : 0f);
			if ( !outs.Contains( e ) ) outs.Add( e );
		}
	}
}
