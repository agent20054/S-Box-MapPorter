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

/// <summary>env_spark: throws electric sparks, now and then by itself while it is on, or when told to. A copy of what Source does:
/// CEnvSpark for when, FX_ElectricSpark for what flies, CParticleCollision for how it falls and bounces. The sparks move here
/// and s&box's particles only draw them, each as a ribbon as long and wide as Source draws it (CTrailParticles).</summary>
public class MpPrtSpark : MpPrtEntity
{
	[Property] public bool StartOn { get; set; }
	/// <summary>The longest wait between two sparks while it is on.</summary>
	[Property] public float MaxDelay { get; set; }
	[Property] public int Magnitude { get; set; } = 1;
	[Property] public int TrailLength { get; set; } = 1;
	/// <summary>The sparks fly the way it faces, not every way.</summary>
	[Property] public bool Directional { get; set; }
	[Property] public string SparkSound { get; set; } = "";
	[Property, TextArea] public string OnSpark { get; set; } = "";

	// what draws them; the glow is only there with the spawnflag for it
	[Property] public ParticleEffect Trails { get; set; }
	[Property] public ParticleEffect Flares { get; set; }
	[Property] public ParticleEffect Smoke { get; set; }
	[Property] public ParticleEffect Glow { get; set; }
	/// <summary>How much wider the spark's picture is than it is high, which s&box multiplies a particle's width by.</summary>
	[Property] public float TrailAspect { get; set; } = 0.5f;
	[Property] public float GlowSize { get; set; }

	class Bit
	{
		public Particle P;
		public Vector3 At;
		public Vector3 Speed;
		public float Age;
		public float Life;
		public float Width;
		public float Length;
		// the few big ones fall faster, and bounce
		public bool Big;
	}

	// a picture that always faces the camera: the flares, the smoke and the glow
	class Puff
	{
		public Particle P;
		public Vector3 At;
		public Vector3 Speed;
		public float Age;
		public float Life;
		// from the middle to the edge
		public float FromSize, ToSize;
		public float FromAlpha, ToAlpha;
		public float Roll, RollSpeed;
		// drawn over what's in front of it, if the spark itself is in sight
		public bool OnTop;
		public bool Fades;
	}

	List<Bit> bits = new List<Bit>();
	List<Puff> puffs = new List<Puff>();
	// the walls around it that big sparks can bounce off
	List<Vector3> wallNormals = new List<Vector3>();
	List<float> wallDistances = new List<float>();
	bool started;
	bool on;
	float next;

	protected override bool Busy() { return on; }

	float Delay() { return 0.1f + Game.Random.Float( 0, Math.Max( MaxDelay, 0 ) ); }

	protected override void Tick()
	{
		if ( !started ) { started = true; on = StartOn; next = Time.Now + 0.1f + Game.Random.Float( 0, 1.5f ); }
		if ( !on || Time.Now < next ) return;
		next = Time.Now + Delay();
		Spark( GameObject );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "startspark" ) SetOn( true );
		else if ( i == "stopspark" ) SetOn( false );
		else if ( i == "togglespark" ) SetOn( !on );
		// Source stops one that was on after this
		else if ( i == "sparkonce" ) { SetOn( false ); Spark( activator ); }
	}

	void SetOn( bool want )
	{
		started = true;
		on = want;
		next = Time.Now;
		if ( on ) Wake();
	}

	void Spark( GameObject activator )
	{
		if ( SparkSound != "" ) Sound.Play( SparkSound, WorldPosition );
		Fire( OnSpark, activator );
		Vector3 at = WorldPosition;
		Vector3 way = Directional ? WorldRotation.Forward : Vector3.Zero;
		if ( Trails != null )
		{
			FindWalls( at );
			int few = (int)(Magnitude * Magnitude * Game.Random.Float( 2, 4 ));
			for ( int i = 0; i < few; i++ )
			{
				Vector3 dir = new Vector3( Game.Random.Float( -1, 1 ), Game.Random.Float( -1, 1 ), Game.Random.Float( 0.5f, 1 ) ) + way * 2;
				Throw( at, dir.Normal * Game.Random.Float( 64, 300 ), Magnitude * Game.Random.Float( 1, 2 ), Game.Random.Float( 2, 5 ), TrailLength * Game.Random.Float( 0.02f, 0.05f ), true );
			}
			int many = Magnitude * Game.Random.Int( 16, 32 );
			for ( int i = 0; i < many; i++ )
			{
				Vector3 dir = new Vector3( Game.Random.Float( -1, 1 ), Game.Random.Float( -1, 1 ), Game.Random.Float( -1, 1 ) ) + way;
				Throw( at, dir.Normal * Game.Random.Float( 128, 256 ), Magnitude * Game.Random.Float( 0.1f, 0.2f ), Game.Random.Float( 2, 4 ), TrailLength * Game.Random.Float( 0.02f, 0.03f ), false );
			}
		}
		// Source removes all of these after 0.2 seconds, though the smoke is made to last a second
		Puff inner = Show( Flares, at, 0.2f, Magnitude * Game.Random.Int( 4, 8 ), 0, 1, 1, 1 );
		if ( inner != null ) inner.OnTop = true;
		float dim = Game.Random.Int( 32, 64 ) / 255f;
		Puff outer = Show( Flares, at, 0.2f, Magnitude * Game.Random.Int( 32, 64 ), 0, dim, dim, 0 );
		if ( outer != null ) { outer.OnTop = true; outer.RollSpeed = Game.Random.Float( -1, 1 ) * 57.29578f; }
		int small = Game.Random.Int( 4, 8 );
		Puff smoke = Show( Smoke, at + new Vector3( Game.Random.Float( -4, 4 ), Game.Random.Float( -4, 4 ), 0 ), 1, small, small * 4, 1, Game.Random.Int( 16, 32 ) / 255f, 0 );
		if ( smoke != null )
		{
			smoke.Speed = new Vector3( Game.Random.Float( -16, 16 ), Game.Random.Float( -16, 16 ), 16 );
			smoke.RollSpeed = Game.Random.Float( -2, 2 ) * 57.29578f;
			smoke.P.Color = new Color( 1, 1, Linear( 200 / 255f ), 1 );
		}
		Puff glow = Show( Glow, at, 0.2f, GlowSize * 0.5f, GlowSize * 0.5f, 1, 25 / 255f, 25 / 255f );
		if ( glow != null ) { glow.Fades = false; glow.Roll = 0; }
		Draw( 0 );
	}

	static float Linear( float gamma ) { return MathF.Pow( gamma, 2.2f ); }

	void Throw( Vector3 at, Vector3 speed, float life, float width, float length, bool big )
	{
		Trails.Paused = true;
		if ( Trails.IsFull ) return;
		Bit b = new Bit();
		b.P = Trails.Emit( at, 0 );
		if ( b.P == null ) return;
		b.At = at;
		b.Speed = speed;
		b.Life = life;
		b.Width = width;
		b.Length = length;
		b.Big = big;
		bits.Add( b );
	}

	Puff Show( ParticleEffect effect, Vector3 at, float life, float fromSize, float toSize, float bright, float fromAlpha, float toAlpha )
	{
		if ( effect == null ) return null;
		effect.Paused = true;
		if ( effect.IsFull ) return null;
		Puff u = new Puff();
		u.P = effect.Emit( at, 0 );
		if ( u.P == null ) return null;
		float tint = Linear( bright );
		u.P.Color = new Color( tint, tint, tint, 1 );
		u.At = at;
		u.Life = life;
		u.FromSize = fromSize;
		u.ToSize = toSize;
		u.FromAlpha = fromAlpha;
		u.ToAlpha = toAlpha;
		u.Roll = Game.Random.Float( 0, 360 );
		u.Fades = true;
		puffs.Add( u );
		return u;
	}

	protected override void OnUpdate()
	{
		if ( bits.Count > 0 || puffs.Count > 0 ) Draw( Time.Delta );
	}

	void Draw( float step )
	{
		for ( int i = bits.Count - 1; i >= 0; i-- )
		{
			Bit b = bits[i];
			if ( step > 0 ) Move( b, step );
			b.Age += step;
			if ( b.Age >= b.Life ) { b.P.Kill(); bits.RemoveAt( i ); continue; }
			// as long as the way it goes in this time, less and less of it, from where it is forwards
			Vector3 tail = b.Speed * Math.Max( b.Length * (1 - b.Age / b.Life), 0.01f );
			b.P.Velocity = tail;
			b.P.Position = b.At + tail;
			float wide = b.Width / TrailAspect;
			b.P.Size = new Vector3( wide, wide, wide );
		}
		if ( puffs.Count == 0 ) return;
		CameraComponent cam = Scene.Camera;
		Vector3 eye = cam != null ? cam.WorldPosition : WorldPosition;
		Vector3 ahead = cam != null ? cam.WorldRotation.Forward : Vector3.Forward;
		float near = cam != null ? cam.ZNear + 1 : 0;
		bool seen = cam != null && !Scene.Trace.Ray( eye, WorldPosition ).WithoutTags( "player", "clip_brush" ).Run().Hit;
		for ( int i = puffs.Count - 1; i >= 0; i-- )
		{
			Puff u = puffs[i];
			u.Age += step;
			u.At += u.Speed * step;
			u.Roll += u.RollSpeed * step;
			if ( u.Age >= u.Life || (u.Fades && u.Age > 0.2f) ) { u.P.Kill(); puffs.RemoveAt( i ); continue; }
			float t = u.Age / u.Life;
			float size = (u.FromSize + (u.ToSize - u.FromSize) * t) * 2;
			float alpha = u.FromAlpha + (u.ToAlpha - u.FromAlpha) * t;
			float far = (u.At - eye).Dot( ahead );
			if ( u.Fades )
			{
				alpha *= Math.Clamp( (far - 16) / 48, 0, 1 );
				if ( !seen ) alpha = 0;
			}
			Vector3 at = u.At;
			// just past where the camera starts to see, and as much smaller, looks the same, and nothing is in front of it there
			if ( u.OnTop && near > 0 && far > near ) { at = eye + (at - eye) * (near / far); size *= near / far; }
			u.P.Position = at;
			u.P.Size = new Vector3( size, size, size );
			u.P.Alpha = alpha;
			u.P.Angles = new Angles( 0, 0, u.Roll );
		}
	}

	protected override void OnDisabled()
	{
		for ( int i = 0; i < bits.Count; i++ ) bits[i].P.Kill();
		for ( int i = 0; i < puffs.Count; i++ ) puffs[i].P.Kill();
		bits.Clear();
		puffs.Clear();
		base.OnDisabled();
	}

	/// <summary>One step of a spark's flight.</summary>
	void Move( Bit b, float step )
	{
		if ( b.Speed == Vector3.Zero ) return;
		b.Speed.z -= (b.Big ? 800 : 400) * step;
		Vector3 to = b.At + b.Speed * step;
		if ( b.Big && Crosses( b.At, to ) )
		{
			SceneTraceResult hit = Wall( b.At, to );
			if ( hit.Hit )
			{
				b.At += b.Speed * ((hit.Fraction - 0.01f) * step);
				// it comes to rest on a floor, and with no speed it has no length left to draw
				if ( hit.Normal.z >= 0.5f && MathF.Abs( b.Speed.z ) <= 48 ) { b.Speed = Vector3.Zero; return; }
				b.Speed -= hit.Normal * (b.Speed.Dot( hit.Normal ) * 2);
				b.Speed *= Game.Random.Float( 0.2f, 0.4f );
				return;
			}
		}
		b.At = to;
	}

	bool Crosses( Vector3 from, Vector3 to )
	{
		for ( int i = 0; i < wallNormals.Count; i++ )
		{
			float a = from.Dot( wallNormals[i] ) - wallDistances[i];
			float z = to.Dot( wallNormals[i] ) - wallDistances[i];
			if ( a >= -0.01f && (a > 0.01f) != (z > 0.01f) ) return true;
		}
		return false;
	}

	/// <summary>Source looks for walls once per burst, along the paths of six sparks of middling speed.</summary>
	void FindWalls( Vector3 at )
	{
		wallNormals.Clear();
		wallDistances.Clear();
		FindWall( at, Vector3.Forward );
		FindWall( at, Vector3.Backward );
		FindWall( at, Vector3.Left );
		FindWall( at, Vector3.Right );
		FindWall( at, Vector3.Up );
		FindWall( at, Vector3.Down );
	}

	void FindWall( Vector3 at, Vector3 way )
	{
		for ( int i = 1; i <= 8; i++ )
		{
			Vector3 to = at + way * (182 * 0.25f);
			to.z -= 800 * 0.25f * 0.5f * (0.25f * i) * (0.25f * i);
			SceneTraceResult hit = Wall( at, to );
			if ( hit.Hit )
			{
				wallNormals.Add( hit.Normal );
				wallDistances.Add( hit.HitPosition.Dot( hit.Normal ) );
				return;
			}
			at = to;
		}
	}

	/// <summary>The first of the map's own walls on a line: Source's sparks go through props.</summary>
	SceneTraceResult Wall( Vector3 from, Vector3 to )
	{
		SceneTrace trace = Scene.Trace.Ray( from, to ).WithoutTags( "player", "clip_brush" );
		SceneTraceResult hit = trace.Run();
		for ( int i = 0; i < 4 && hit.Hit && hit.GameObject != null && hit.Collider is ModelCollider; i++ )
		{
			trace = trace.IgnoreGameObject( hit.GameObject );
			hit = trace.Run();
		}
		return hit;
	}
}
