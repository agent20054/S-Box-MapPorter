using System;
using System.Collections.Generic;

// Runtime behaviour for effects converted from Source maps by MapPorter: screen shakes, particles, falling snow, the sun's
// glow and point_message texts. Kept apart from MapEntities.csx, in the same plain C#.

/// <summary>env_shake: shakes the view of a player near it when told to (UTIL_ScreenShake: less with distance, and only
/// for players on the ground unless it shakes in the air).</summary>
public class MapShake : MapEntity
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
public class MapParticles : MapEntity
{
	[Property] public bool StartOn { get; set; }
	[Property] public float DrawDistance { get; set; }

	bool started;
	bool on;
	bool running;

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
public class MapSnowfall : Component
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

/// <summary>env_sun: a glow in the sky's direction, largest and faintest 40 degrees off the middle of the view, smallest and
/// brightest when looked at (CGlowOverlay::CalcSpriteColorAndSize). Whatever is in front of the sky covers it.</summary>
public class MapSun : MapEntity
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
public class MapMessage : MapEntity
{
	[Property] public string Message { get; set; } = "";
	[Property] public float Radius { get; set; } = 128;
	[Property] public bool StartOn { get; set; } = true;

	TextRenderer text;
	bool started;
	bool on;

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
