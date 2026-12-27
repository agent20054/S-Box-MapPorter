using System;
using System.Collections.Generic;

// Runtime behaviour for effects converted from Source maps by MapPorter: screen shakes, particles, falling snow and rain, the sun's
// glow and point_message texts. Kept apart from MpPrtEntities.csx, in the same plain C#.

/// <summary>env_shake: shakes the view of a player near it when told to (UTIL_ScreenShake: less with distance, and only
/// for players on the ground unless it shakes in the air).</summary>
public class MpPrtShake : MpPrtEntity
{
	[Property] public float Amplitude { get; set; } = 4;
	[Property] public float Frequency { get; set; } = 40;
	[Property] public float Duration { get; set; } = 1;
	[Property] public float Radius { get; set; } = 500;
	[Property] public bool Everyone { get; set; }
	[Property] public bool InAir { get; set; }

	CameraEffectSystem.ScreenShake shake;

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "startshake" ) StartShake();
		else if ( i == "stopshake" ) StopShake();
	}

	void StopShake()
	{
		if ( shake == null ) return;
		shake.Stop();
		shake = null;
	}

	void StartShake()
	{
		CameraComponent cam = Scene.Camera;
		if ( cam == null ) return;
		Vector3 at = cam.WorldPosition;
		foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() )
		{
			if ( p.IsProxy ) continue;
			if ( !InAir && !p.IsOnGround ) return;
			at = p.WorldPosition + Vector3.Up * 36;
			break;
		}
		float amplitude = Amplitude > 16 ? 16 : Amplitude;
		if ( !Everyone && Radius > 0 )
		{
			float d = at.Distance( WorldPosition );
			if ( d >= Radius ) return;
			amplitude *= 1 - d / Radius;
		}
		StopShake();
		CameraEffectSystem system = Scene.GetSystem<CameraEffectSystem>();
		if ( system != null ) shake = system.AddShake( cam, amplitude, Frequency, Duration );
	}
}

/// <summary>info_particle_system: Start and Stop its emitters. Like the engine, it doesn't run further from the camera than
/// the system's own maximum draw distance.</summary>
public class MpPrtParticles : MpPrtEntity
{
	[Property] public bool StartOn { get; set; }
	[Property] public float DrawDistance { get; set; }

	bool started;
	bool on;
	bool running;

	// it stops when the camera is far away, so it keeps looking
	protected override bool Busy() { return on && DrawDistance > 0; }

	protected override void Tick()
	{
		if ( !started ) { started = true; on = StartOn; }
		bool near = true;
		if ( DrawDistance > 0 && Scene.Camera != null ) near = Scene.Camera.WorldPosition.Distance( WorldPosition ) < DrawDistance;
		bool want = on && near;
		if ( want == running ) return;
		running = want;
		foreach ( ParticleEmitter e in GameObject.Components.GetAll<ParticleEmitter>( FindMode.EverythingInSelfAndDescendants ) ) e.Enabled = want;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		started = true;
		string i = input.ToLower();
		if ( i == "start" ) on = true;
		else if ( i == "stop" || i == "stopplayendcap" || i == "destroyimmediately" ) on = false;
	}
}

/// <summary>func_precipitation, snowfall: Source tries to make 500 flakes a second around the player, in a cube 512 units
/// across inside the snow (2048 from outside it), and keeps those that fall inside the volume.</summary>
public class MpPrtSnowfall : Component
{
	[Property] public Vector3 Mins { get; set; }
	[Property] public Vector3 Maxs { get; set; }

	ParticleBoxEmitter emitter;

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor || Scene.Camera == null ) return;
		if ( emitter == null ) emitter = GameObject.Components.Get<ParticleBoxEmitter>( FindMode.EverythingInSelfAndDescendants );
		if ( emitter == null ) return;
		Vector3 eye = Scene.Camera.WorldPosition;
		bool inside = eye.x > Mins.x && eye.x < Maxs.x && eye.y > Mins.y && eye.y < Maxs.y && eye.z > Mins.z && eye.z < Maxs.z;
		float r = inside ? 256 : 1024;
		Vector3 a = new Vector3( Math.Max( Mins.x, eye.x - r ), Math.Max( Mins.y, eye.y - r ), Math.Max( Mins.z, eye.z - r ) );
		Vector3 b = new Vector3( Math.Min( Maxs.x, eye.x + r ), Math.Min( Maxs.y, eye.y + r ), Math.Min( Maxs.z, eye.z + r ) );
		bool any = a.x < b.x && a.y < b.y && a.z < b.z;
		if ( any )
		{
			Vector3 s = b - a;
			Vector3 all = inside ? new Vector3( 512, 512, 512 ) : Maxs - Mins;
			float part = (s.x / all.x) * (s.y / all.y) * (s.z / all.z);
			float rate = 500 * (part > 1 ? 1 : part);
			emitter.GameObject.WorldPosition = (a + b) * 0.5f;
			emitter.Size = s;
			emitter.Rate = new ParticleFloat( rate, rate );
		}
		if ( emitter.Enabled != any ) emitter.Enabled = any;
	}
}

/// <summary>func_precipitation, rain (CClient_Precipitation in Source): drops start in a square 1500 units across, up to 512
/// units above the player and never above the volume, unless something is over that spot. Each falls 600 units a second, drawn
/// as a streak a tenth of a second long, and ends at the first thing under it. Everything about a drop is settled when it
/// starts, so that the engine alone moves the thousands there are.</summary>
public class MpPrtRain : Component
{
	[Property] public Vector3 Mins { get; set; }
	[Property] public Vector3 Maxs { get; set; }
	/// <summary>Drops per square unit each second: renderamt 255 is 0.001.</summary>
	[Property] public float Density { get; set; }
	/// <summary>Water surfaces the rain ends at: height, least x and y, greatest x and y, for each.</summary>
	[Property] public string Water { get; set; } = "";

	const float Across = 1500;
	const float Speed = 600;
	const float Width = 0.5f;
	// how many spots are looked at anew each frame, and how long what was found there holds
	const int Looks = 12;
	const float Fresh = 10;

	ParticleEffect effect;
	float[] water;
	float left;
	// for each square of the volume: where rain starts (Dry: under a roof), where it lands, and when and from which height
	// that was looked at
	// (a plain number: s&box's script reader takes only literals in a const)
	const float Dry = 1000000000f;
	float cell;
	int across, along;
	float[] starts, lands, looked, heights;

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor || Scene.Camera == null ) return;
		if ( effect == null ) effect = GameObject.Components.Get<ParticleEffect>( FindMode.EverythingInSelfAndDescendants );
		if ( effect == null ) return;
		Emit( Scene.Camera.WorldPosition );
	}

	void Emit( Vector3 eye )
	{
		float feet = eye.z - 64;
		float top = Math.Min( Maxs.z, feet + 512 );
		float x0 = Math.Max( Mins.x, eye.x - Across * 0.5f );
		float y0 = Math.Max( Mins.y, eye.y - Across * 0.5f );
		float x1 = Math.Min( Maxs.x, eye.x + Across * 0.5f );
		float y1 = Math.Min( Maxs.y, eye.y + Across * 0.5f );
		if ( x0 >= x1 || y0 >= y1 || top <= Mins.z ) { left = 0; return; }
		if ( starts == null ) Prepare();

		left += (x1 - x0) * (y1 - y0) * Math.Min( Density, 0.01f ) * Math.Min( Time.Delta, 0.075f );
		int count = (int)left;
		left -= count;
		float life = (Maxs.z - Mins.z) / 425;
		float half = Math.Max( 1, Screen.Width * 0.5f );
		int looks = Looks;
		for ( int i = 0; i < count && !effect.IsFull; i++ )
		{
			float x = Game.Random.Float( x0, x1 );
			float y = Game.Random.Float( y0, y1 );
			int at = Math.Clamp( (int)((y - Mins.y) / cell), 0, along - 1 ) * across + Math.Clamp( (int)((x - Mins.x) / cell), 0, across - 1 );
			if ( looks > 0 && (Time.Now - looked[at] > Fresh || Math.Abs( heights[at] - feet ) > 24) )
			{
				looks--;
				Look( at, x, y, feet, top );
			}
			if ( looked[at] < 0 || starts[at] == Dry ) continue;
			float start = Math.Min( starts[at], top );
			float fall = (start - lands[at]) / Speed;
			if ( fall <= 0 ) continue;
			Particle p = effect.Emit( new Vector3( x, y, start ) );
			if ( p == null ) return;
			p.Velocity = new Vector3( 0, 0, -Speed );
			// as old as makes it end when it lands
			p.Age = Math.Max( 0, life - fall );
			// never thinner than a pixel, but fainter instead
			float dx = x - eye.x;
			float dy = y - eye.y;
			float pixels = Width * half / MathF.Sqrt( dx * dx + dy * dy + 128 * 128 );
			float width = Width;
			float alpha = 0.4f;
			if ( pixels < 1 )
			{
				alpha *= pixels;
				width /= pixels;
			}
			// s&box takes half the width
			p.Size = new Vector3( width * 0.5f, width * 0.5f, width * 0.5f );
			p.Alpha = MathF.Pow( alpha, 0.8f );
		}
	}

	void Prepare()
	{
		float x = Maxs.x - Mins.x;
		float y = Maxs.y - Mins.y;
		cell = Math.Max( 32, Math.Max( x, y ) / 256 );
		across = (int)(x / cell) + 1;
		along = (int)(y / cell) + 1;
		starts = new float[across * along];
		lands = new float[across * along];
		looked = new float[across * along];
		heights = new float[across * along];
		for ( int i = 0; i < looked.Length; i++ ) looked[i] = -1000;
	}

	/// <summary>Whether rain falls at this spot, and from where to where.</summary>
	void Look( int at, float x, float y, float feet, float top )
	{
		looked[at] = Time.Now;
		heights[at] = feet;
		starts[at] = Dry;
		Vector3 start = new Vector3( x, y, top );
		// under a roof: no rain here. Under a sky lower than that, it starts at the sky. Clip brushes only stop players.
		SceneTraceResult up = Scene.Trace.Ray( start.WithZ( Math.Min( feet + 36, top - 1 ) ), start ).WithoutTags( "player", "clip_brush" ).Run();
		if ( up.StartedSolid ) return;
		if ( up.Hit )
		{
			if ( up.GameObject == null || !up.GameObject.Tags.Has( "sky_brush" ) ) return;
			start = up.HitPosition - Vector3.Up;
		}
		Vector3 bottom = start.WithZ( Math.Min( Mins.z, start.z - 1 ) );
		SceneTraceResult down = Scene.Trace.Ray( start, bottom ).WithoutTags( "player", "clip_brush" ).Run();
		Vector3 end = down.Hit ? down.HitPosition : bottom;
		starts[at] = start.z;
		lands[at] = Math.Max( end.z, WaterUnder( start, end ) );
	}

	float WaterUnder( Vector3 from, Vector3 end )
	{
		if ( water == null )
		{
			string[] parts = Water.Split( new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries );
			water = new float[parts.Length];
			for ( int i = 0; i < parts.Length; i++ ) water[i] = float.Parse( parts[i], System.Globalization.CultureInfo.InvariantCulture );
		}
		float best = end.z;
		for ( int i = 0; i + 4 < water.Length; i += 5 )
			if ( water[i] < from.z && water[i] > best && end.x >= water[i + 1] && end.y >= water[i + 2] && end.x <= water[i + 3] && end.y <= water[i + 4] ) best = water[i];
		return best;
	}
}

/// <summary>env_sun: a glow in the sky's direction, largest and faintest 40 degrees off the middle of the view, smallest and
/// brightest when looked at (CGlowOverlay::CalcSpriteColorAndSize). Whatever is in front of the sky covers it.</summary>
public class MpPrtSun : MpPrtEntity
{
	[Property] public Vector3 Direction { get; set; }
	[Property] public float Size { get; set; } = 16;
	[Property] public Color GlowColor { get; set; } = Color.White;
	[Property] public bool StartOn { get; set; } = true;

	SpriteRenderer sprite;
	bool off;

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "turnon" ) off = false;
		else if ( i == "turnoff" ) off = true;
	}

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor ) return;
		CameraComponent cam = Scene.Camera;
		if ( sprite == null ) sprite = GameObject.Components.Get<SpriteRenderer>( FindMode.EverythingInSelf );
		if ( sprite == null || cam == null ) return;
		float edge = 0.7660444f;
		float dot = Vector3.Dot( Direction, cam.WorldRotation.Forward );
		float t = (dot - edge) / (1 - edge);
		bool show = !off && t > 0;
		if ( sprite.Enabled != show ) sprite.Enabled = show;
		if ( !show ) return;
		float far = cam.ZFar * 0.9f;
		GameObject.WorldPosition = cam.WorldPosition + Direction * far;
		// Source's size is half the sprite, 100 units from the eye
		float size = (150 + (70 - 150) * t) * Size * 2 * far / 100;
		sprite.Size = new Vector2( size, size );
		sprite.Color = new Color( GlowColor.r * t, GlowColor.g * t, GlowColor.b * t, 1 );
	}
}

/// <summary>point_message: a text that shows while a player is within its radius.</summary>
public class MpPrtMessage : MpPrtEntity
{
	[Property] public string Message { get; set; } = "";
	[Property] public float Radius { get; set; } = 128;
	[Property] public bool StartOn { get; set; } = true;

	TextRenderer text;
	bool started;
	bool on;

	protected override bool Busy() { return on; }

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		started = true;
		if ( i == "enable" ) on = true;
		else if ( i == "disable" ) on = false;
	}

	protected override void Tick()
	{
		if ( !started ) { started = true; on = StartOn; }
		CameraComponent cam = Scene.Camera;
		if ( cam == null ) return;
		float d = cam.WorldPosition.Distance( WorldPosition );
		bool show = on && d <= Radius;
		if ( text == null )
		{
			if ( !show ) return;
			text = GameObject.Components.Create<TextRenderer>();
			text.Text = Message;
			text.Color = Color.White;
			text.FontSize = 32;
			text.Billboard = TextRenderer.BillboardMode.Always;
		}
		if ( text.Enabled != show ) text.Enabled = show;
		// the engine draws it in a small font of one size on screen
		if ( show ) text.Scale = d * 0.0006f;
	}
}

/// <summary>env_wind: a wind with a random strength, and now and then a gust that also turns it (CEnvWindShared::WindThink).</summary>
public class MpPrtWind : MpPrtEntity
{
	[Property] public float MinWind { get; set; } = 20;
	[Property] public float MaxWind { get; set; } = 50;
	[Property] public float MinGust { get; set; } = 100;
	[Property] public float MaxGust { get; set; } = 250;
	[Property] public float MinGustDelay { get; set; } = 10;
	[Property] public float MaxGustDelay { get; set; } = 20;
	[Property] public float GustDuration { get; set; } = 5;
	[Property] public float GustDirChange { get; set; } = 20;
	[Property] public float Yaw { get; set; }

	/// <summary>The wind now, in units a second.</summary>
	public Vector3 Velocity { get; set; }

	bool gusting = true;
	float switchAt;
	float varyAt;
	float aim;
	float speed;
	float turn;
	float vary = 1;

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor ) return;
		float now = Time.Now;
		if ( now >= varyAt )
		{
			varyAt = now + 0.1f;
			turn = Game.Random.Float( -10, 10 );
			vary = Game.Random.Float( 0.8f, 1.2f );
		}
		if ( now >= switchAt )
		{
			if ( gusting )
			{
				aim = Game.Random.Float( MinWind, MaxWind );
				switchAt = now + MinGustDelay + Game.Random.Float( 0, MaxGustDelay );
			}
			else
			{
				aim = Game.Random.Float( MinGust, MaxGust );
				Yaw += Game.Random.Float( -GustDirChange, GustDirChange );
				switchAt = now + GustDuration;
			}
			gusting = !gusting;
		}
		if ( speed < aim ) speed = Math.Min( aim, speed + 150 * Time.Delta );
		else speed = Math.Max( aim, speed - 15 * Time.Delta );
		Velocity = Rotation.FromYaw( Yaw + turn ).Forward * speed * vary;
	}
}

/// <summary>A hanging rope that sways: Source's rope simulation, run while the camera is within 1000 units of it. The map's
/// env_wind moves it, or small gusts of its own when there is none.</summary>
public class MpPrtRope : Component
{
	[Property] public float Slack { get; set; }
	[Property] public bool Dangling { get; set; }

	LineRenderer line;
	MpPrtWind wind;
	Vector3[] pos;
	Vector3[] prev;
	Vector3 first;
	Vector3 last;
	float spring;
	float owed;
	Vector3 gust;
	float gustTime;
	float gustLength = 1;
	float nextGust;

	void Setup()
	{
		line = GameObject.GetComponent<LineRenderer>();
		if ( line == null || line.VectorPoints == null || line.VectorPoints.Count < 4 ) { line = null; Enabled = false; return; }
		foreach ( MpPrtWind w in Scene.GetAllComponents<MpPrtWind>() ) { wind = w; break; }
		// every third point is a node, the ones between only round the curve
		int n = (line.VectorPoints.Count - 1) / 3 + 1;
		pos = new Vector3[n];
		prev = new Vector3[n];
		for ( int i = 0; i < n; i++ ) { pos[i] = line.VectorPoints[i * 3]; prev[i] = pos[i]; }
		first = pos[0];
		last = pos[n - 1];
		float length = 0;
		// a dangling rope hangs from one end: its links show its length
		if ( Dangling ) { for ( int i = 1; i < n; i++ ) length += pos[i].Distance( pos[i - 1] ); spring = length / (n - 1); }
		else spring = Math.Max( 0, ((int)first.Distance( last ) + Slack - 100) / (n - 1) );
	}

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor || Scene.Camera == null ) return;
		if ( pos == null ) { Setup(); if ( pos == null ) return; }
		Vector3 eye = Scene.Camera.WorldPosition;
		Vector3 along = last - first;
		float t = along.LengthSquared > 0 ? Math.Clamp( Vector3.Dot( eye - first, along ) / along.LengthSquared, 0, 1 ) : 0;
		if ( eye.Distance( first + along * t ) > 1000 ) return;

		gustTime += Time.Delta;
		nextGust -= Time.Delta;
		if ( nextGust <= 0 )
		{
			gust = Vector3.Random.Normal * 50 * Game.Random.Float( -1, 1 );
			gustTime = 0;
			gustLength = Game.Random.Float( 2, 3 );
			nextGust = Game.Random.Float( 3, 4 );
		}
		Vector3 push = new Vector3( 0, 0, -1500 );
		if ( wind != null && wind.Velocity.Length > 0 ) push += wind.Velocity * 10;
		else if ( gustTime < gustLength ) push += gust * (1 - MathF.Cos( gustTime / gustLength * MathF.PI ));

		owed = Math.Min( owed + Time.Delta, 0.1f );
		bool moved = false;
		while ( owed >= 0.02f ) { owed -= 0.02f; Step( push * 0.0002f ); moved = true; }
		if ( moved ) Draw();
	}

	void Step( Vector3 fall )
	{
		int n = pos.Length;
		for ( int i = 0; i < n; i++ )
		{
			Vector3 was = pos[i];
			pos[i] += (pos[i] - prev[i]) * 0.98f + fall;
			prev[i] = was;
		}
		for ( int k = 0; k < 3; k++ )
		{
			for ( int i = 0; i + 1 < n; i++ )
			{
				Vector3 to = pos[i] - pos[i + 1];
				float len = to.Length;
				if ( len <= spring || len < 0.00001f ) continue;
				to = to * (1 - spring / len) * 0.5f;
				pos[i] -= to;
				pos[i + 1] += to;
			}
			pos[0] = first;
			if ( !Dangling ) pos[n - 1] = last;
		}
	}

	void Draw()
	{
		int n = pos.Length;
		List<Vector3> points = new List<Vector3>( n * 3 );
		for ( int i = 0; i + 1 < n; i++ )
		{
			Vector3 a = pos[Math.Max( 0, i - 1 )];
			Vector3 b = pos[i];
			Vector3 c = pos[i + 1];
			Vector3 d = pos[Math.Min( n - 1, i + 2 )];
			for ( int s = 0; s < 3; s++ )
			{
				float t = s / 3f;
				points.Add( (b * 2 + (c - a) * t + (a * 2 - b * 5 + c * 4 - d) * t * t + (b * 3 - a - c * 3 + d) * t * t * t) * 0.5f );
			}
		}
		points.Add( pos[n - 1] );
		line.VectorPoints = points;
	}
}

/// <summary>env_bubbles (CBubbling, the FizzEffect message): every so often a few bubbles start at the bottom of the volume and
/// wobble up to its top.</summary>
public class MpPrtBubbles : MpPrtEntity
{
	[Property] public bool StartOn { get; set; } = true;
	[Property] public Vector3 Mins { get; set; }
	[Property] public Vector3 Maxs { get; set; }
	[Property] public int Density { get; set; } = 2;
	[Property] public float Frequency { get; set; } = 2;
	/// <summary>How fast they drift sideways, and which way.</summary>
	[Property] public float Current { get; set; }
	[Property] public float Yaw { get; set; }
	/// <summary>The picture's size in pixels, which is its size in units at scale 1.</summary>
	[Property] public float SpriteSize { get; set; } = 16;

	ParticleEffect effect;
	bool started;
	bool on;
	float next;

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		bool want = on;
		if ( i == "activate" ) want = true;
		else if ( i == "deactivate" ) want = false;
		else if ( i == "toggle" ) want = !on;
		else if ( i == "setcurrent" ) { Current = ParseFloat( param ); return; }
		else if ( i == "setdensity" ) { Density = (int)ParseFloat( param ); return; }
		else if ( i == "setfrequency" ) { Frequency = ParseFloat( param ); return; }
		else return;
		started = true;
		if ( want && !on ) next = Time.Now;
		on = want;
	}

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor ) return;
		if ( effect == null ) effect = GameObject.Components.Get<ParticleEffect>( FindMode.EverythingInSelf );
		if ( effect == null ) return;
		if ( !started ) { started = true; on = StartOn; next = Time.Now + 2; }
		if ( on && Time.Now >= next )
		{
			next = Time.Now + (Frequency > 19 ? 0.5f : 2.5f - 0.1f * Frequency);
			for ( int i = 0; i <= Density && !effect.IsFull; i++ ) Bubble();
		}
		if ( effect.ParticleCount == 0 ) return;
		foreach ( Particle p in effect.Particles )
		{
			// the wobble: ten units either way at full size, a little less and a little later across it
			float scale = p.Size.x * 2 / SpriteSize;
			float t = p.Velocity.z + Time.Now * 5.5f;
			p.Velocity = new Vector3( MathF.Cos( t ) * 55 * scale + MathF.Cos( Yaw * MathF.PI / 180 ) * Current, MathF.Cos( t + 0.7f ) * 44 * scale + MathF.Sin( Yaw * MathF.PI / 180 ) * Current, p.Velocity.z );
		}
	}

	void Bubble()
	{
		float up = Game.Random.Float( 80, 140 );
		Particle p = effect.Emit( new Vector3( Game.Random.Float( Mins.x, Maxs.x ), Game.Random.Float( Mins.y, Maxs.y ), Mins.z ) );
		if ( p == null ) return;
		p.Velocity = new Vector3( 0, 0, up );
		// as old as makes it end at the top (the effect gives each 30 seconds)
		p.Age = Math.Max( 0, 30 - Math.Max( 0.05f, (Maxs.z - Mins.z) / up - 0.1f ) );
		// s&box takes half the width
		float half = SpriteSize / Game.Random.Float( 2, 5 ) * 0.5f;
		p.Size = new Vector3( half, half, half );
	}
}

/// <summary>env_spark: throws electric sparks, now and then by itself while it is on, or when told to.</summary>
public class MpPrtSpark : MpPrtEntity
{
	[Property] public bool StartOn { get; set; }
	/// <summary>The longest wait between two sparks while it is on.</summary>
	[Property] public float MaxDelay { get; set; }
	[Property] public float Magnitude { get; set; } = 1;
	[Property] public float TrailLength { get; set; } = 1;
	[Property] public bool Glow { get; set; }
	/// <summary>The sparks fly the way it faces, not every way.</summary>
	[Property] public bool Directional { get; set; }
	[Property] public string SparkSound { get; set; } = "";

	ParticleEffect effect;
	SpriteRenderer flash;
	bool started;
	bool on;
	float next;
	float flashEnds;

	protected override bool Busy() { return on || flashEnds > 0; }

	float Delay() { return 0.1f + Game.Random.Float( 0, Math.Max( MaxDelay, 0 ) ); }

	protected override void Tick()
	{
		if ( !started ) { started = true; on = StartOn; next = Time.Now + Delay(); }
		if ( flashEnds > 0 && Time.Now >= flashEnds )
		{
			flashEnds = 0;
			if ( flash != null ) flash.Enabled = false;
		}
		if ( !on || Time.Now < next ) return;
		next = Time.Now + Delay();
		Spark();
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		started = true;
		if ( i == "startspark" ) SetOn( true );
		else if ( i == "stopspark" ) SetOn( false );
		else if ( i == "togglespark" ) SetOn( !on );
		else if ( i == "sparkonce" ) { Spark(); Wake(); }
	}

	void SetOn( bool want )
	{
		on = want;
		next = Time.Now + Delay();
		if ( on ) Wake();
	}

	void Spark()
	{
		if ( effect == null ) effect = GameObject.Components.Get<ParticleEffect>( FindMode.EverythingInSelfAndDescendants );
		if ( effect == null ) return;
		if ( SparkSound != "" ) Sound.Play( SparkSound, WorldPosition );
		// a few that fly far and fall, and a burst of short ones
		int few = (int)(Magnitude * Magnitude * Game.Random.Float( 2, 4 ));
		for ( int i = 0; i < few; i++ ) Bit( Magnitude * Game.Random.Float( 1, 2 ), Magnitude * Game.Random.Float( 64, 128 ), 1.75f );
		int many = (int)(Magnitude * Game.Random.Float( 16, 32 ));
		for ( int i = 0; i < many; i++ ) Bit( Magnitude * Game.Random.Float( 0.1f, 0.2f ), Magnitude * Game.Random.Float( 128, 256 ), 1 );
		if ( flash == null ) flash = GameObject.Components.Get<SpriteRenderer>( FindMode.EverythingInSelfAndDescendants );
		if ( flash == null ) return;
		float size = Magnitude * Game.Random.Float( 12, 24 ) * (Glow ? 2 : 1);
		flash.Size = new Vector2( size, size );
		flash.Enabled = true;
		flashEnds = Time.Now + 0.1f;
	}

	void Bit( float life, float speed, float half )
	{
		if ( effect.IsFull ) return;
		Particle p = effect.Emit( WorldPosition );
		if ( p == null ) return;
		Vector3 way = new Vector3( Game.Random.Float( -1, 1 ), Game.Random.Float( -1, 1 ), Game.Random.Float( -1, 1 ) );
		if ( Directional ) way = WorldRotation.Forward + way * 0.5f;
		p.Velocity = way.Normal * speed;
		p.Size = new Vector3( half, half, half );
		p.DeathTime = p.BornTime + life;
	}
}
