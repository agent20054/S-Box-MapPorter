using System;
using System.Collections.Generic;

// Runtime behaviour for brush entities converted from Source maps by MapPorter.
// A script file (.csx): addon projects load these, not compiled C# code.
// Written in plain C# (no pattern matching, LINQ, lambdas, tuples or async) because the script interpreter supports a subset.
//   MpPrtMover        func_door / func_movelinear: slides along a direction
//   MpPrtButton       func_button: fires outputs like "Elevator1,Open,,1"
//   MpPrtDoorRotating prop_door_rotating: swings around its hinge
//   MpPrtPressRelay   on each brush piece, so the Use key reaches the entity on its parent

/// <summary>Runs the map's entities. A big map has a thousand of them and nearly all are at rest, so only those that are
/// moving, waiting or watching do any work, and finding one by its name doesn't search the map. Made when first needed, one
/// for each scene.</summary>
public sealed class MpPrtWorld : Component
{
	/// <summary>Every enabled entity, in the order they were enabled.</summary>
	public readonly List<MpPrtEntity> All = new List<MpPrtEntity>();
	readonly Dictionary<string, List<MpPrtEntity>> byName = new Dictionary<string, List<MpPrtEntity>>();
	readonly List<MpPrtEntity> awake = new List<MpPrtEntity>();
	readonly List<MpPrtEntity> step = new List<MpPrtEntity>();
	readonly List<MpPrtLadder> ladders = new List<MpPrtLadder>();
	/// <summary>The players, read once a step.</summary>
	public readonly List<PlayerController> Players = new List<PlayerController>();
	/// <summary>Where each of them was a step ago.</summary>
	public readonly List<Vector3> Before = new List<Vector3>();
	readonly Dictionary<PlayerController, Vector3> last = new Dictionary<PlayerController, Vector3>();

	/// <summary>A door has begun to open, or an areaportal was switched: what lies behind has to be drawn in this very frame.</summary>
	public bool PortalsChanged;

	public static MpPrtWorld Of( Scene scene )
	{
		foreach ( MpPrtWorld w in scene.GetAllComponents<MpPrtWorld>() ) return w;
		GameObject go = scene.CreateObject( true );
		go.Name = "MapPorter entities";
		go.NetworkMode = NetworkMode.Never;
		return go.Components.Create<MpPrtWorld>();
	}

	public void Add( MpPrtEntity e )
	{
		if ( All.Contains( e ) ) return;
		All.Add( e );
		Index( e );
	}

	void Index( MpPrtEntity e )
	{
		string n = e.TargetName.ToLower();
		if ( n == "" ) return;
		List<MpPrtEntity> list = null;
		if ( !byName.TryGetValue( n, out list ) ) { list = new List<MpPrtEntity>(); byName[n] = list; }
		list.Add( e );
	}

	void Unindex( MpPrtEntity e )
	{
		List<MpPrtEntity> list = null;
		if ( byName.TryGetValue( e.TargetName.ToLower(), out list ) ) list.Remove( e );
	}

	public void Remove( MpPrtEntity e )
	{
		All.Remove( e );
		awake.Remove( e );
		Unindex( e );
	}

	public void Rename( MpPrtEntity e, string name )
	{
		Unindex( e );
		e.TargetName = name;
		Index( e );
	}

	public void Wake( MpPrtEntity e ) { awake.Add( e ); }
	public void Add( MpPrtLadder l ) { ladders.Add( l ); }
	public void Remove( MpPrtLadder l ) { ladders.Remove( l ); }

	/// <summary>Adds the entities with this name to a list ("name*" matches a prefix, as in Source).</summary>
	public void Find( string name, List<MpPrtEntity> into )
	{
		string n = name.ToLower();
		if ( n.EndsWith( "*" ) && n.Length > 1 )
		{
			n = n.Substring( 0, n.Length - 1 );
			for ( int i = 0; i < All.Count; i++ ) if ( All[i].TargetName.ToLower().StartsWith( n ) ) into.Add( All[i] );
			return;
		}
		List<MpPrtEntity> list = null;
		if ( byName.TryGetValue( n, out list ) ) into.AddRange( list );
	}

	public MpPrtEntity First( string name )
	{
		if ( !name.EndsWith( "*" ) )
		{
			List<MpPrtEntity> list = null;
			if ( byName.TryGetValue( name.ToLower(), out list ) && list.Count > 0 ) return list[0];
			return null;
		}
		string n = name.Substring( 0, name.Length - 1 ).ToLower();
		for ( int i = 0; i < All.Count; i++ ) if ( All[i].TargetName.ToLower().StartsWith( n ) ) return All[i];
		return null;
	}

	protected override void OnFixedUpdate()
	{
		Players.Clear();
		Before.Clear();
		bool climbing = false;
		foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() )
		{
			Players.Add( p );
			Vector3 was = p.WorldPosition;
			last.TryGetValue( p, out was );
			// new here, or put somewhere else: not a way they went
			if ( !last.ContainsKey( p ) || was.Distance( p.WorldPosition ) > 1024 ) was = p.WorldPosition;
			Before.Add( was );
			if ( p.IsClimbing ) climbing = true;
		}
		if ( climbing ) for ( int l = 0; l < ladders.Count; l++ ) ladders[l].Step( Players );
		// an entity can wake, disable or remove others while it runs
		step.Clear();
		step.AddRange( awake );
		for ( int i = 0; i < step.Count; i++ )
		{
			MpPrtEntity e = step[i];
			if ( !e.IsValid || !e.Awake || e.Run() ) continue;
			e.Awake = false;
			awake.Remove( e );
		}
		// (after the triggers, so that a teleport isn't taken for a way they went)
		last.Clear();
		for ( int i = 0; i < Players.Count; i++ ) if ( Players[i].IsValid ) last[Players[i]] = Players[i].WorldPosition;
	}
}

/// <summary>A named map entity that outputs can target (the Source "targetname").</summary>
public class MpPrtEntity : Component
{
	[Property] public string TargetName { get; set; } = "";

	// outputs waiting for their delay: target, input, param, fire time
	List<string> pendingTarget = new List<string>();
	List<string> pendingInput = new List<string>();
	List<string> pendingParam = new List<string>();
	List<float> pendingTime = new List<float>();
	List<GameObject> pendingActivator = new List<GameObject>();

	[Property, TextArea] public string OnUser1 { get; set; } = "";
	[Property, TextArea] public string OnUser2 { get; set; } = "";
	[Property, TextArea] public string OnUser3 { get; set; } = "";
	[Property, TextArea] public string OnUser4 { get; set; } = "";

	/// <summary>Names given to players by "!activator,AddOutput,targetname X" (a Source teleport trick).</summary>
	public static readonly Dictionary<string, GameObject> Aliases = new Dictionary<string, GameObject>();

	MpPrtWorld world;
	/// <summary>Whether it runs every step. It falls asleep by itself once it is at rest.</summary>
	public bool Awake { get; set; }

	protected MpPrtWorld World
	{
		get
		{
			if ( world == null || !world.IsValid ) { world = MpPrtWorld.Of( Scene ); world.Add( this ); }
			return world;
		}
	}

	bool joined;

	// not in OnEnabled: that also runs while the map is still loading, when other objects can't be made yet
	protected override void OnStart()
	{
		joined = true;
		Join();
	}

	protected override void OnEnabled() { if ( joined ) Join(); }

	void Join()
	{
		if ( Scene.IsEditor ) return;
		World.Add( this );
		Wake();
	}

	protected override void OnDisabled()
	{
		Awake = false;
		if ( world != null && world.IsValid ) world.Remove( this );
	}

	/// <summary>Makes it run from the next step on, until it is at rest again.</summary>
	public void Wake()
	{
		if ( Awake || !Active ) return;
		Awake = true;
		World.Wake( this );
	}

	/// <summary>One step. False once it is at rest: no output waiting, and nothing of its own to do.</summary>
	public bool Run()
	{
		if ( pendingTime.Count > 0 ) DispatchDue();
		Tick();
		return pendingTime.Count > 0 || Busy();
	}

	/// <summary>Whether it still has something to do every step. Inputs and the Use key wake it again.</summary>
	protected virtual bool Busy() { return false; }

	/// <summary>Handle a Source input such as Open, Close, Toggle, Press.</summary>
	public virtual void HandleInput( string input, string param, GameObject activator ) { }

	/// <summary>Changes one of the entity's Source keys (the AddOutput input). False if it has no such key.</summary>
	public virtual bool SetKey( string key, string value ) { return false; }

	public virtual bool CanUse() { return false; }

	/// <summary>Called when a player presses Use on this entity or one of its pieces.</summary>
	public virtual bool Use( GameObject activator ) { return false; }

	/// <summary>Queues outputs written as "target,input,param,delay" lines.</summary>
	public void Fire( string outputs, GameObject activator )
	{
		if ( outputs == null || outputs.Length == 0 ) return;
		string[] lines = outputs.Split( '\n' );
		// "X,Open" and "X,Close" fired together act as a toggle (a common Source elevator trick)
		for ( int i = 0; i < lines.Length; i++ )
		{
			string[] p = lines[i].Split( ',' );
			if ( p.Length < 2 ) continue;
			string target = p[0].Trim();
			string input = p[1].Trim();
			string param = "";
			if ( p.Length > 2 ) param = p[2];
			float delay = 0;
			if ( p.Length > 3 ) delay = ParseFloat( p[3] );
			string lower = input.ToLower();
			if ( lower == "open" && HasPair( lines, target, "close" ) ) input = "Toggle";
			else if ( lower == "close" && HasPair( lines, target, "open" ) ) continue;
			pendingTarget.Add( target );
			pendingInput.Add( input );
			pendingParam.Add( param );
			pendingTime.Add( Time.Now + delay );
			pendingActivator.Add( activator );
		}
		DispatchDue();
		if ( pendingTime.Count > 0 ) Wake();
	}

	static bool HasPair( string[] lines, string target, string input )
	{
		for ( int i = 0; i < lines.Length; i++ )
		{
			string[] p = lines[i].Split( ',' );
			if ( p.Length < 2 ) continue;
			if ( p[0].Trim().ToLower() == target.ToLower() && p[1].Trim().ToLower() == input ) return true;
		}
		return false;
	}

	protected static float ParseFloat( string s )
	{
		float f = 0;
		if ( float.TryParse( s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f ) ) return f;
		return 0;
	}

	/// <summary>Sends every queued output whose time has come.</summary>
	protected void DispatchDue()
	{
		int i = 0;
		while ( i < pendingTime.Count )
		{
			if ( pendingTime[i] > Time.Now ) { i++; continue; }
			string target = pendingTarget[i];
			string input = pendingInput[i];
			string param = pendingParam[i];
			GameObject activator = pendingActivator[i];
			pendingTarget.RemoveAt( i );
			pendingInput.RemoveAt( i );
			pendingParam.RemoveAt( i );
			pendingTime.RemoveAt( i );
			pendingActivator.RemoveAt( i );
			string want = target.ToLower();
			string lin = input.ToLower();
			if ( want == "!self" || want == "!caller" ) { Deliver( this, lin, input, param, activator ); continue; }
			if ( want == "!activator" || want == "!player" )
			{
				GameObject who = activator;
				if ( who == null ) foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() ) { who = p.GameObject; break; }
				if ( who == null ) continue;
				MpPrtEntity me = who.GetComponent<MpPrtEntity>();
				if ( me != null ) { Deliver( me, lin, input, param, activator ); continue; }
				// a player: AddOutput targetname, and which fog it sees
				if ( lin == "addoutput" ) Rename( who, param );
				else if ( lin == "setfogcontroller" ) MpPrtFog.Activate( Scene, param );
				continue;
			}
			List<MpPrtEntity> hit = new List<MpPrtEntity>();
			World.Find( want, hit );
			for ( int h = 0; h < hit.Count; h++ ) if ( hit[h].IsValid ) Deliver( hit[h], lin, input, param, activator );
		}
	}

	protected virtual void Tick() { }

	/// <summary>Inputs every entity understands, then the entity's own.</summary>
	static void Deliver( MpPrtEntity e, string lin, string input, string param, GameObject activator )
	{
		if ( lin == "kill" ) { e.GameObject.Destroy(); return; }
		if ( lin == "fireuser1" ) { e.Fire( e.OnUser1, activator ); return; }
		if ( lin == "fireuser2" ) { e.Fire( e.OnUser2, activator ); return; }
		if ( lin == "fireuser3" ) { e.Fire( e.OnUser3, activator ); return; }
		if ( lin == "fireuser4" ) { e.Fire( e.OnUser4, activator ); return; }
		if ( lin == "addoutput" )
		{
			// "target Red_Tele1": a key and its new value
			string pt = param.Trim();
			int space = pt.IndexOf( ' ' );
			string key = space < 0 ? pt.ToLower() : pt.Substring( 0, space ).ToLower();
			string value = space < 0 ? "" : pt.Substring( space + 1 ).Trim();
			if ( key == "targetname" ) { e.World.Rename( e, value ); return; }
			if ( e.SetKey( key, value ) ) { e.Wake(); return; }
		}
		e.HandleInput( input, param, activator );
		e.Wake();
	}

	static void Rename( GameObject who, string param )
	{
		string pt = param.Trim();
		if ( !pt.ToLower().StartsWith( "targetname" ) ) return;
		string name = pt.Substring( 10 ).Trim().ToLower();
		List<string> drop = new List<string>();
		foreach ( KeyValuePair<string, GameObject> kv in Aliases ) if ( kv.Value == who ) drop.Add( kv.Key );
		for ( int i = 0; i < drop.Count; i++ ) Aliases.Remove( drop[i] );
		if ( name != "" ) Aliases[name] = who;
	}

	/// <summary>The first map entity with this name ("name*" matches a prefix, as in Source).</summary>
	public static MpPrtEntity FindEntity( Scene scene, string name )
	{
		if ( name == null || name == "" ) return null;
		return MpPrtWorld.Of( scene ).First( name );
	}

	/// <summary>Moves a player (or any object) to a spot, optionally facing a yaw, and stops it.</summary>
	public static void MoveTo( GameObject who, Vector3 pos, bool face, float yaw )
	{
		PlayerController pc = who.GetComponent<PlayerController>();
		who.WorldPosition = pos;
		if ( pc == null ) return;
		if ( pc.Body != null ) pc.Body.Velocity = Vector3.Zero;
		if ( face ) pc.EyeAngles = new Angles( 0, yaw, 0 );
	}

	SoundHandle moveSound;

	/// <summary>Plays a converted Source sound (a .sound asset path) on this object.</summary>
	protected void PlaySound( string sound )
	{
		if ( sound == null || sound == "" ) return;
		SoundHandle h = Sound.Play( sound, WorldPosition );
		if ( h == null ) return;
		h.Parent = GameObject;
		StopMoveSound();
		moveSound = h;
	}

	protected void StopMoveSound()
	{
		if ( moveSound == null ) return;
		moveSound.Stop( 0.15f );
		moveSound = null;
	}
}

/// <summary>func_door / func_movelinear: slides between closed (0) and open (1).</summary>
public class MpPrtMover : MpPrtEntity
{
	/// <summary>World direction it opens towards.</summary>
	[Property] public Vector3 MoveDirection { get; set; } = Vector3.Up;
	[Property] public float Distance { get; set; } = 64;
	[Property] public float Speed { get; set; } = 100;
	/// <summary>Seconds before closing again; -1 stays open.</summary>
	[Property] public float Wait { get; set; } = -1;
	[Property] public float StartPosition { get; set; } = 0;
	/// <summary>func_door: the map has it closed, and it jumps to StartPosition when the game starts. A func_movelinear is
	/// already at its StartPosition in the map.</summary>
	[Property] public bool PlacedClosed { get; set; }
	[Property] public bool UseOpens { get; set; }
	[Property] public bool TouchOpens { get; set; }
	[Property] public bool Toggle { get; set; }
	[Property] public bool Locked { get; set; }
	/// <summary>Half-size of the box players must be in to open it by touch.</summary>
	[Property] public Vector3 TouchExtents { get; set; } = new Vector3( 64, 64, 64 );
	[Property, TextArea] public string OnOpen { get; set; } = "";
	[Property, TextArea] public string OnClose { get; set; } = "";
	[Property, TextArea] public string OnFullyOpen { get; set; } = "";
	[Property, TextArea] public string OnFullyClosed { get; set; } = "";
	[Property] public string OpenStartSound { get; set; } = "";
	[Property] public string OpenStopSound { get; set; } = "";
	[Property] public string CloseStartSound { get; set; } = "";
	[Property] public string CloseStopSound { get; set; } = "";

	public float Position { get; set; }
	public float Goal { get; set; }
	/// <summary>How far it jumped from its place in the map when the game started.</summary>
	public Vector3 StartJump { get; set; }

	Vector3 closedPos;
	Vector3 dir;
	float arrivedAt;
	bool arrived = true;
	// a door that starts open stays open: only opening it starts the wait before it closes
	bool closesItself;

	protected override void OnStart()
	{
		dir = MoveDirection.Normal;
		closedPos = WorldPosition;
		if ( PlacedClosed ) StartJump = dir * Distance * StartPosition;
		else closedPos = closedPos - dir * Distance * StartPosition;
		Position = StartPosition;
		Goal = StartPosition;
		base.OnStart();
	}

	public override bool CanUse() { return UseOpens && !Locked; }

	public override bool Use( GameObject activator )
	{
		if ( !CanUse() ) return false;
		if ( Goal > 0.5f && (Toggle || Wait < 0) ) Close( activator );
		else Open( activator );
		return true;
	}

	public void Open( GameObject activator )
	{
		Wake();
		if ( Goal == 1 ) return;
		Goal = 1;
		World.PortalsChanged = true;
		closesItself = true;
		arrived = false;
		PlaySound( OpenStartSound );
		Fire( OnOpen, activator );
	}

	public void Close( GameObject activator )
	{
		Wake();
		if ( Goal == 0 ) return;
		Goal = 0;
		arrived = false;
		PlaySound( CloseStartSound );
		Fire( OnClose, activator );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "open" ) Open( activator );
		else if ( i == "close" ) Close( activator );
		else if ( i == "toggle" )
		{
			if ( Goal > 0.5f ) Close( activator );
			else Open( activator );
		}
		else if ( i == "lock" ) Locked = true;
		else if ( i == "unlock" ) Locked = false;
		else if ( i == "setposition" )
		{
			// func_movelinear: move to a fraction of the way (0 closed, 1 open)
			float f = 0;
			if ( !float.TryParse( param.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f ) ) return;
			if ( f < 0 ) f = 0;
			if ( f > 1 ) f = 1;
			if ( f == Goal ) return;
			bool opening = f > Goal;
			Goal = f;
			World.PortalsChanged = true;
			arrived = false;
			PlaySound( opening ? OpenStartSound : CloseStartSound );
		}
		else if ( i == "setspeed" )
		{
			float sp = 0;
			if ( float.TryParse( param.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sp ) && sp > 0 ) Speed = sp;
		}
	}

	protected override void Tick()
	{
		if ( IsProxy ) return;

		if ( TouchOpens && !Locked && Goal < 1 && PlayerNear() ) Open( null );

		if ( Position != Goal )
		{
			float step = 1;
			if ( Distance > 0 ) step = Speed * Time.Delta / Distance;
			if ( Position < Goal )
			{
				Position = Position + step;
				if ( Position > Goal ) Position = Goal;
			}
			else
			{
				Position = Position - step;
				if ( Position < Goal ) Position = Goal;
			}
		}
		else if ( !arrived )
		{
			arrived = true;
			arrivedAt = Time.Now;
			StopMoveSound();
			if ( Goal >= 1 ) { PlaySound( OpenStopSound ); Fire( OnFullyOpen, null ); }
			else if ( Goal <= 0 ) { PlaySound( CloseStopSound ); Fire( OnFullyClosed, null ); }
			else PlaySound( OpenStopSound );
		}
		else if ( Goal >= 1 && closesItself && Wait >= 0 && !Toggle && Time.Now - arrivedAt > Wait )
		{
			if ( !(TouchOpens && PlayerNear()) ) Close( null );
		}

		WorldPosition = closedPos + dir * Distance * Position;
	}

	protected override bool Busy()
	{
		return Position != Goal || !arrived || (TouchOpens && !Locked) || (Goal >= 1 && closesItself && Wait >= 0 && !Toggle);
	}

	bool PlayerNear()
	{
		Vector3 min = closedPos - TouchExtents;
		Vector3 max = closedPos + TouchExtents;
		foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() )
		{
			Vector3 v = p.WorldPosition;
			if ( v.x >= min.x && v.y >= min.y && v.z >= min.z && v.x <= max.x && v.y <= max.y && v.z <= max.z ) return true;
		}
		return false;
	}
}

/// <summary>func_button: fires its outputs when used.</summary>
public class MpPrtButton : MpPrtEntity
{
	/// <summary>Fired when the button is shot or hit (Source's OnDamaged).</summary>
	[Property, TextArea] public string OnDamaged { get; set; } = "";
	/// <summary>Source flag 512: damage presses it too.</summary>
	[Property] public bool DamageActivates { get; set; }

	// s&box scripts can't implement IDamageable (it takes an "in" parameter), so shots can't reach this yet
	public void Damaged( GameObject attacker )
	{
		Fire( OnDamaged, attacker );
		if ( DamageActivates ) Press( attacker );
	}

	[Property, TextArea] public string OnPressed { get; set; } = "";
	[Property] public float Wait { get; set; } = 1;
	[Property] public bool UseActivates { get; set; } = true;
	[Property] public string PressSound { get; set; } = "";
	[Property] public bool Locked { get; set; }
	/// <summary>Toggle button (Source flag 32): each press flips it in or out.</summary>
	[Property] public bool Toggle { get; set; }
	[Property, TextArea] public string OnIn { get; set; } = "";
	[Property, TextArea] public string OnOut { get; set; } = "";
	[Property, TextArea] public string OnUseLocked { get; set; } = "";

	float lastPressed = -1000;
	bool isIn;
	float outAt = -1;
	GameObject outActivator;

	public override bool CanUse() { return UseActivates && (Toggle || Wait < 0 || Time.Now - lastPressed > Wait); }

	public override bool Use( GameObject activator )
	{
		if ( !CanUse() ) return false;
		Press( activator );
		return true;
	}

	void Press( GameObject activator )
	{
		if ( Locked ) { Fire( OnUseLocked, activator ); return; }
		if ( Toggle )
		{
			isIn = !isIn;
			PlaySound( PressSound );
			Fire( OnPressed, activator );
			Fire( isIn ? OnIn : OnOut, activator );
			return;
		}
		if ( isIn ) return;
		if ( Wait >= 0 && Time.Now - lastPressed < Wait ) return;
		lastPressed = Time.Now;
		isIn = true;
		PlaySound( PressSound );
		Fire( OnPressed, activator );
		Fire( OnIn, activator );
		// it pops back out after Wait seconds; -1 stays in
		if ( Wait >= 0 ) { outAt = Time.Now + Wait; outActivator = activator; Wake(); }
	}

	protected override bool Busy() { return outAt >= 0; }

	protected override void Tick()
	{
		if ( outAt < 0 || Time.Now < outAt ) return;
		outAt = -1;
		isIn = false;
		Fire( OnOut, outActivator );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "press" ) Press( activator );
		else if ( i == "pressin" ) { if ( !isIn ) { if ( Toggle ) Press( activator ); else { isIn = true; Fire( OnPressed, activator ); Fire( OnIn, activator ); } } }
		else if ( i == "pressout" ) { if ( isIn ) { if ( Toggle ) Press( activator ); else { isIn = false; outAt = -1; Fire( OnOut, activator ); } } }
		else if ( i == "lock" ) Locked = true;
		else if ( i == "unlock" ) Locked = false;
	}
}

/// <summary>prop_door_rotating: swings around its hinge (the model origin) away from whoever opens it.</summary>
public class MpPrtDoorRotating : MpPrtEntity, Component.IPressable
{
	[Property] public float Distance { get; set; } = 90;
	/// <summary>func_door_rotating: closed in the map, but swings open at once when the game starts.</summary>
	[Property] public bool StartOpen { get; set; }
	/// <summary>Degrees per second.</summary>
	[Property] public float Speed { get; set; } = 100;
	/// <summary>Seconds before closing again; -1 stays open.</summary>
	[Property] public float Wait { get; set; } = -1;
	[Property] public bool Locked { get; set; }
	[Property] public bool UseOpens { get; set; } = true;
	/// <summary>0 = either way, 1 = forward only, 2 = backward only (Source "opendir").</summary>
	[Property] public int OpenDirection { get; set; }
	/// <summary>Name of the paired door that opens and closes with this one (Source "slavename").</summary>
	[Property] public string Slave { get; set; } = "";
	/// <summary>0 swings around the vertical axis, 1 around X, 2 around Y (func_door_rotating flags).</summary>
	[Property] public int Axis { get; set; }
	[Property] public string MoveSound { get; set; } = "";
	[Property] public string OpenSound { get; set; } = "";
	[Property] public string CloseSound { get; set; } = "";
	[Property] public string LockedSound { get; set; } = "";
	[Property, TextArea] public string OnOpen { get; set; } = "";
	[Property, TextArea] public string OnClose { get; set; } = "";

	public float Angle { get; set; }
	public float Goal { get; set; }

	Rotation closedRot;
	bool haveClosedRot;
	float openedAt;
	bool closesItself;

	protected override void OnStart()
	{
		CaptureClosed();
		if ( StartOpen ) { Angle = Distance; Goal = Distance; }
		base.OnStart();
	}

	void CaptureClosed()
	{
		if ( haveClosedRot ) return;
		closedRot = WorldRotation;
		haveClosedRot = true;
	}

	public override bool CanUse() { return UseOpens && !Locked; }

	public override bool Use( GameObject activator )
	{
		if ( Locked ) { PlaySound( LockedSound ); return false; }
		if ( !CanUse() ) return false;
		if ( Goal != 0 ) Close();
		else Open( activator );
		return true;
	}

	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e )
	{
		if ( !CanUse() ) return null;
		if ( Goal != 0 ) return new IPressable.Tooltip( "Close", "door_front", null );
		return new IPressable.Tooltip( "Open", "door_front", null );
	}

	bool IPressable.CanPress( IPressable.Event e ) { return UseOpens; }

	bool IPressable.Press( IPressable.Event e )
	{
		GameObject who = null;
		if ( e.Source != null ) who = e.Source.GameObject;
		return Use( who );
	}

	public void Open( GameObject activator )
	{
		OpenSelf( activator );
		MpPrtDoorRotating other = Partner();
		if ( other != null ) other.OpenSelf( activator );
	}

	public void Close()
	{
		CloseSelf();
		MpPrtDoorRotating other = Partner();
		if ( other != null ) other.CloseSelf();
	}

	void OpenSelf( GameObject activator )
	{
		if ( Goal != 0 ) return;
		CaptureClosed();
		float amount = Math.Abs( Distance );
		float goal = Distance;
		if ( OpenDirection == 2 ) goal = -Distance;
		else if ( OpenDirection == 0 )
		{
			// a positive yaw swings the door toward its back, so open away from whoever used it
			goal = amount;
			if ( activator != null )
			{
				Vector3 toActivator = activator.WorldPosition - WorldPosition;
				if ( Vector3.Dot( toActivator, closedRot.Forward ) < 0 ) goal = -amount;
			}
		}
		Goal = goal;
		World.PortalsChanged = true;
		Wake();
		openedAt = Time.Now;
		closesItself = true;
		PlaySound( MoveSound );
		Fire( OnOpen, activator );
	}

	void CloseSelf()
	{
		if ( Goal == 0 ) return;
		Goal = 0;
		Wake();
		PlaySound( MoveSound );
		Fire( OnClose, null );
	}

	protected override bool Busy() { return Angle != Goal || (Goal != 0 && closesItself && Wait >= 0); }

	/// <summary>The door named by Slave, or the door that names this one as its slave.</summary>
	MpPrtDoorRotating Partner()
	{
		foreach ( MpPrtDoorRotating d in Scene.GetAllComponents<MpPrtDoorRotating>() )
		{
			if ( d == this ) continue;
			if ( Slave != "" && d.TargetName.ToLower() == Slave.ToLower() ) return d;
			if ( TargetName != "" && d.Slave.ToLower() == TargetName.ToLower() ) return d;
		}
		return null;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "open" ) Open( activator );
		else if ( i == "close" ) Close();
		else if ( i == "toggle" )
		{
			if ( Goal != 0 ) Close();
			else Open( activator );
		}
		else if ( i == "lock" ) Locked = true;
		else if ( i == "unlock" ) Locked = false;
	}

	protected override void Tick()
	{
		if ( IsProxy ) return;
		if ( Angle != Goal )
		{
			float before = Angle;
			float step = Speed * Time.Delta;
			if ( Angle < Goal )
			{
				Angle = Angle + step;
				if ( Angle > Goal ) Angle = Goal;
			}
			else
			{
				Angle = Angle - step;
				if ( Angle < Goal ) Angle = Goal;
			}
			if ( Angle == Goal && before != Goal )
			{
				if ( Goal == 0 ) PlaySound( CloseSound );
				else PlaySound( OpenSound );
			}
		}
		else if ( Goal != 0 && closesItself && Wait >= 0 && Time.Now - openedAt > Wait + Math.Abs( Distance ) / Math.Max( 1, Speed ) )
		{
			Close();
		}
		if ( !haveClosedRot ) return;
		Rotation turn = Rotation.FromYaw( Angle );
		if ( Axis == 1 ) turn = Rotation.FromRoll( Angle );
		else if ( Axis == 2 ) turn = Rotation.FromPitch( Angle );
		WorldRotation = closedRot * turn;
	}
}

/// <summary>Lets the Use key on a brush piece reach the MpPrtEntity on its parent.</summary>
public class MpPrtPressRelay : Component, Component.IPressable
{
	MpPrtEntity Target()
	{
		if ( GameObject.Parent == null ) return null;
		return GameObject.Parent.GetComponent<MpPrtEntity>();
	}

	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e )
	{
		MpPrtEntity t = Target();
		if ( t == null || !t.CanUse() ) return null;
		return new IPressable.Tooltip( "Use", "touch_app", null );
	}

	bool IPressable.CanPress( IPressable.Event e )
	{
		MpPrtEntity t = Target();
		return t != null && t.CanUse();
	}

	bool IPressable.Press( IPressable.Event e )
	{
		MpPrtEntity t = Target();
		if ( t == null ) return false;
		GameObject who = null;
		if ( e.Source != null ) who = e.Source.GameObject;
		return t.Use( who );
	}
}

/// <summary>trigger_multiple / trigger_once: fires outputs when players walk in and out of a volume.</summary>
public class MpPrtTrigger : MpPrtEntity
{
	[Property] public Vector3 Extents { get; set; } = new Vector3( 32, 32, 32 );
	/// <summary>The brushes inside the box when it isn't one plain box: "nx ny nz distance" for each side, sides separated by
	/// commas and brushes by semicolons, relative to this object.</summary>
	[Property] public string Shape { get; set; } = "";
	/// <summary>Seconds between OnTrigger while someone stays inside; -1 fires once and never again.</summary>
	[Property] public float Wait { get; set; } = 1;
	[Property] public bool Disabled { get; set; }
	/// <summary>trigger_teleport: the named entity players are moved to.</summary>
	[Property] public string TeleportTo { get; set; } = "";
	/// <summary>trigger_teleport: keeps the player's offset from this entity at the destination.</summary>
	[Property] public string Landmark { get; set; } = "";
	/// <summary>trigger_hurt: damage a second to everyone inside (negative heals).</summary>
	[Property] public float Damage { get; set; }
	[Property, TextArea] public string OnTrigger { get; set; } = "";
	[Property, TextArea] public string OnStartTouch { get; set; } = "";
	[Property, TextArea] public string OnStartTouchAll { get; set; } = "";
	[Property, TextArea] public string OnEndTouch { get; set; } = "";
	[Property, TextArea] public string OnEndTouchAll { get; set; } = "";

	List<GameObject> inside = new List<GameObject>();
	List<GameObject> now = new List<GameObject>();

	protected override bool Busy() { return !Disabled; }
	float nextTrigger;
	float nextHurt;
	string notFound = "";

	void Hurt( GameObject who, float amount )
	{
		foreach ( Component c in who.Components.GetAll( FindMode.EnabledInSelfAndDescendants ) )
		{
			Component.IDamageable d = c as Component.IDamageable;
			if ( d == null ) continue;
			if ( amount < 0 )
			{
				if ( d.MaxHealth <= 0 ) continue;
				d.Health = MathF.Min( d.MaxHealth, d.Health - amount );
			}
			// (calling OnDamage isn't allowed in s&box scripts: it takes an "in" parameter, so hurting lowers health to 1 at most)
			else d.Health = MathF.Max( MathF.Min( d.Health, 1 ), d.Health - amount );
			return;
		}
	}
	bool spent;

	// the sides of the Shape brushes, four numbers each, and where each brush's numbers end
	List<float> sides;
	List<int> ends;

	void ReadShape()
	{
		sides = new List<float>();
		ends = new List<int>();
		if ( Shape == "" ) return;
		string[] brushes = Shape.Split( ';' );
		for ( int b = 0; b < brushes.Length; b++ )
		{
			string[] planes = brushes[b].Split( ',' );
			for ( int p = 0; p < planes.Length; p++ )
			{
				string[] n = planes[p].Trim().Split( ' ' );
				for ( int k = 0; k < 4; k++ ) sides.Add( float.Parse( n[k], System.Globalization.CultureInfo.InvariantCulture ) );
			}
			ends.Add( sides.Count );
		}
	}

	/// <summary>Whether the hull of a player standing at this spot touches one of the Shape brushes.</summary>
	bool TouchesShape( Vector3 feet )
	{
		if ( sides == null ) ReadShape();
		if ( ends.Count == 0 ) return true;
		Vector3 c = feet + new Vector3( 0, 0, 36 ) - WorldPosition;
		int i = 0;
		for ( int b = 0; b < ends.Count; b++ )
		{
			bool touches = true;
			while ( i < ends[b] )
			{
				float reach = 16 * MathF.Abs( sides[i] ) + 16 * MathF.Abs( sides[i + 1] ) + 36 * MathF.Abs( sides[i + 2] );
				if ( sides[i] * c.x + sides[i + 1] * c.y + sides[i + 2] * c.z - sides[i + 3] > reach ) touches = false;
				i = i + 4;
			}
			if ( touches ) return true;
		}
		return false;
	}

	protected override void Tick()
	{
		if ( IsProxy || Disabled ) return;
		Vector3 c = WorldPosition;
		// the player's hull (32 wide, 72 tall) touching the box
		Vector3 min = c - Extents - new Vector3( 16, 16, 72 );
		Vector3 max = c + Extents + new Vector3( 16, 16, 0 );
		now.Clear();
		List<PlayerController> players = World.Players;
		for ( int n = 0; n < players.Count; n++ )
		{
			PlayerController p = players[n];
			if ( !p.IsValid ) continue;
			Vector3 v = p.WorldPosition;
			// Source tests the whole way since the last step: nobody is too fast for a thin trigger
			Vector3 way = World.Before[n] - v;
			if ( Math.Max( v.x, v.x + way.x ) < min.x || Math.Max( v.y, v.y + way.y ) < min.y || Math.Max( v.z, v.z + way.z ) < min.z ) continue;
			if ( Math.Min( v.x, v.x + way.x ) > max.x || Math.Min( v.y, v.y + way.y ) > max.y || Math.Min( v.z, v.z + way.z ) > max.z ) continue;
			int steps = (int)(way.Length / 16) + 1;
			for ( int s = 0; s <= steps; s++ )
			{
				Vector3 at = v + way * ((float)s / steps);
				if ( at.x < min.x || at.y < min.y || at.z < min.z || at.x > max.x || at.y > max.y || at.z > max.z || !TouchesShape( at ) ) continue;
				now.Add( p.GameObject );
				break;
			}
		}
		if ( now.Count == 0 && inside.Count == 0 ) return;
		for ( int i = 0; i < now.Count; i++ )
		{
			if ( inside.Contains( now[i] ) ) continue;
			if ( inside.Count == 0 ) Fire( OnStartTouchAll, now[i] );
			inside.Add( now[i] );
			Fire( OnStartTouch, now[i] );
		}
		// Source teleports whoever is touching, not only whoever just walked in: an output can name the destination later
		if ( TeleportTo != "" && !Disabled ) for ( int t = 0; t < now.Count; t++ ) Teleport( now[t] );
		int k = 0;
		while ( k < inside.Count )
		{
			if ( now.Contains( inside[k] ) ) { k++; continue; }
			GameObject left = inside[k];
			inside.RemoveAt( k );
			Fire( OnEndTouch, left );
			if ( inside.Count == 0 ) Fire( OnEndTouchAll, left );
		}
		if ( Damage != 0 && inside.Count > 0 && Time.Now >= nextHurt )
		{
			// Source hurts every half second, half the damage a second each time
			nextHurt = Time.Now + 0.5f;
			for ( int h = 0; h < inside.Count; h++ ) Hurt( inside[h], Damage * 0.5f );
		}
		if ( inside.Count > 0 && !spent && Time.Now >= nextTrigger )
		{
			Fire( OnTrigger, inside[0] );
			if ( Wait < 0 ) spent = true;
			else nextTrigger = Time.Now + Wait;
		}
	}

	void Teleport( GameObject who )
	{
		MpPrtEntity dest = FindEntity( Scene, TeleportTo );
		if ( dest == null )
		{
			if ( notFound != TeleportTo ) Log.Info( "MapPorter: " + TargetName + " teleports to " + TeleportTo + " (not found)" );
			notFound = TeleportTo;
			return;
		}
		Log.Info( "MapPorter: " + TargetName + " teleports to " + TeleportTo );
		Vector3 pos = dest.WorldPosition;
		MpPrtEntity mark = Landmark == "" ? null : FindEntity( Scene, Landmark );
		if ( mark != null ) pos = pos + (who.WorldPosition - mark.WorldPosition);
		MoveTo( who, pos, mark == null, dest.WorldRotation.Yaw() );
		// they stay in "inside" until the next tick finds them gone, which fires OnEndTouch
	}

	public override bool SetKey( string key, string value )
	{
		float v = 0;
		if ( key == "target" ) TeleportTo = value;
		else if ( key == "landmark" ) Landmark = value;
		else if ( key == "wait" && float.TryParse( value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v ) ) Wait = v;
		else if ( key == "damage" && float.TryParse( value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v ) ) Damage = v;
		else return false;
		return true;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "enable" ) Disabled = false;
		else if ( i == "disable" ) { Disabled = true; inside.Clear(); }
		else if ( i == "toggle" ) Disabled = !Disabled;
		else if ( i == "setdamage" )
		{
			float v = 0;
			if ( float.TryParse( param.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v ) ) Damage = v;
		}
	}
}

/// <summary>logic_relay / logic_auto: passes a Trigger input (or the map starting) on to its outputs.</summary>
public class MpPrtLogic : MpPrtEntity
{
	[Property] public bool AutoFire { get; set; }
	[Property] public bool Disabled { get; set; }
	[Property] public bool OnlyOnce { get; set; }
	[Property, TextArea] public string OnTrigger { get; set; } = "";

	bool fired;
	bool started;

	protected override void Tick()
	{
		if ( IsProxy || started ) return;
		started = true;
		if ( AutoFire ) Trigger( null );
	}

	void Trigger( GameObject activator )
	{
		if ( Disabled || (OnlyOnce && fired) ) return;
		fired = true;
		Fire( OnTrigger, activator );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "trigger" ) Trigger( activator );
		else if ( i == "enable" ) Disabled = false;
		else if ( i == "disable" ) Disabled = true;
		else if ( i == "toggle" ) Disabled = !Disabled;
	}
}

/// <summary>point_teleport: moves a named entity (or the player who caused it) here on Teleport.</summary>
public class MpPrtPointTeleport : MpPrtEntity
{
	[Property] public string Target { get; set; } = "";

	public override bool SetKey( string key, string value )
	{
		if ( key != "target" ) return false;
		Target = value;
		return true;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		if ( input.ToLower() != "teleport" && input.ToLower() != "teleportentity" ) return;
		GameObject who = null;
		if ( input.ToLower() == "teleportentity" || Target.ToLower() == "!activator" || Target.ToLower() == "!player" ) who = activator;
		else
		{
			MpPrtEntity e = FindEntity( Scene, Target );
			if ( e != null ) who = e.GameObject;
			else if ( Aliases.ContainsKey( Target.ToLower() ) ) who = Aliases[Target.ToLower()];
		}
		if ( who == null && Target.ToLower() == "!player" )
		{
			foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() ) { who = p.GameObject; break; }
		}
		if ( who == null ) return;
		MoveTo( who, WorldPosition, true, WorldRotation.Yaw() );
	}
}

/// <summary>logic_timer: fires OnTimer every RefireTime seconds (or a random time between the bounds).</summary>
public class MpPrtTimer : MpPrtEntity
{
	[Property] public float RefireTime { get; set; } = 1;
	[Property] public bool UseRandomTime { get; set; }
	[Property] public float LowerRandomBound { get; set; } = 1;
	[Property] public float UpperRandomBound { get; set; } = 5;
	[Property] public bool Disabled { get; set; }
	[Property, TextArea] public string OnTimer { get; set; } = "";

	float next = -1;

	protected override bool Busy() { return !Disabled; }

	float Interval()
	{
		if ( UseRandomTime ) return LowerRandomBound + Game.Random.NextSingle() * (UpperRandomBound - LowerRandomBound);
		return RefireTime > 0.01f ? RefireTime : 0.01f;
	}

	protected override void Tick()
	{
		if ( IsProxy || Disabled ) return;
		if ( next < 0 ) { next = Time.Now + Interval(); return; }
		if ( Time.Now < next ) return;
		next = Time.Now + Interval();
		Fire( OnTimer, null );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "enable" ) { Disabled = false; next = -1; }
		else if ( i == "disable" ) Disabled = true;
		else if ( i == "toggle" ) { Disabled = !Disabled; next = -1; }
		else if ( i == "firetimer" ) { Fire( OnTimer, activator ); next = Time.Now + Interval(); }
		else if ( i == "refiretime" ) { float f = 0; if ( float.TryParse( param, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f ) ) RefireTime = f; }
		else if ( i == "resettimer" ) next = Time.Now + Interval();
	}
}

/// <summary>math_counter: a number other entities add to; fires OnHitMax / OnHitMin at its limits.</summary>
public class MpPrtCounter : MpPrtEntity
{
	[Property] public float Value { get; set; }
	[Property] public float Min { get; set; }
	[Property] public float Max { get; set; }
	[Property] public bool Disabled { get; set; }
	[Property, TextArea] public string OnHitMax { get; set; } = "";
	[Property, TextArea] public string OnHitMin { get; set; } = "";

	void Set( float v, GameObject activator )
	{
		bool limited = Max > Min || Max != 0 || Min != 0;
		if ( limited && v >= Max ) { v = Max; if ( Value < Max ) { Value = v; Fire( OnHitMax, activator ); return; } }
		if ( limited && v <= Min ) { v = Min; if ( Value > Min ) { Value = v; Fire( OnHitMin, activator ); return; } }
		Value = v;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		float f = 0;
		float.TryParse( param, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f );
		if ( i == "enable" ) Disabled = false;
		else if ( i == "disable" ) Disabled = true;
		if ( Disabled ) return;
		if ( i == "add" ) Set( Value + f, activator );
		else if ( i == "subtract" ) Set( Value - f, activator );
		else if ( i == "multiply" ) Set( Value * f, activator );
		else if ( i == "divide" && f != 0 ) Set( Value / f, activator );
		else if ( i == "setvalue" || i == "setvaluenofire" ) Set( f, activator );
		else if ( i == "sethitmax" ) Max = f;
		else if ( i == "sethitmin" ) Min = f;
	}
}

/// <summary>logic_case: compares InValue against Case01..Case16 and fires the matching OnCaseNN.</summary>
public class MpPrtCase : MpPrtEntity
{
	[Property] public string Cases { get; set; } = "";
	[Property, TextArea] public string CaseOutputs { get; set; } = "";
	[Property, TextArea] public string OnDefault { get; set; } = "";

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		string[] cases = Cases.Split( (char)31 );
		string[] outs = CaseOutputs.Split( (char)30 );
		if ( i == "invalue" )
		{
			for ( int k = 0; k < cases.Length && k < outs.Length; k++ )
			{
				if ( cases[k] != "" && cases[k].ToLower() == param.Trim().ToLower() ) { Fire( outs[k], activator ); return; }
			}
			Fire( OnDefault, activator );
		}
		else if ( i == "pickrandom" || i == "pickrandomshuffle" )
		{
			List<int> used = new List<int>();
			for ( int k = 0; k < cases.Length && k < outs.Length; k++ ) if ( outs[k] != "" ) used.Add( k );
			if ( used.Count == 0 ) return;
			int pick = used[Game.Random.Next( used.Count )];
			Fire( outs[pick], activator );
		}
	}
}

/// <summary>func_brush / func_wall_toggle and named props: shown, hidden and made solid or not by outputs.</summary>
public class MpPrtBrush : MpPrtEntity
{
	[Property] public bool StartDisabled { get; set; }

	bool started;
	bool visible = true;

	protected override void Tick()
	{
		if ( started ) return;
		started = true;
		if ( StartDisabled ) SetVisible( false );
	}

	void SetVisible( bool on )
	{
		visible = on;
		foreach ( ModelRenderer r in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = on;
		foreach ( Collider c in GameObject.Components.GetAll<Collider>( FindMode.EverythingInSelfAndDescendants ) ) c.Enabled = on;
	}

	void SetColor( string param )
	{
		string[] p = param.Trim().Split( ' ' );
		if ( p.Length < 3 ) return;
		float r = 0, g = 0, b = 0;
		float.TryParse( p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out r );
		float.TryParse( p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out g );
		float.TryParse( p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out b );
		Color c = new Color( r / 255f, g / 255f, b / 255f, 1 );
		foreach ( MeshComponent m in GameObject.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ) ) m.Color = c;
		foreach ( ModelRenderer r2 in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) ) r2.Tint = c;
	}

	void SetSolid( bool on )
	{
		foreach ( Collider c in GameObject.Components.GetAll<Collider>( FindMode.EverythingInSelfAndDescendants ) )
		{
			MeshComponent mc = c as MeshComponent;
			if ( mc != null ) continue;
			c.Enabled = on;
		}
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "enable" || i == "turnon" ) SetVisible( true );
		else if ( i == "disable" || i == "turnoff" ) SetVisible( false );
		else if ( i == "toggle" ) SetVisible( !visible );
		else if ( i == "color" ) SetColor( param );
		else if ( i == "disablecollision" ) SetSolid( false );
		else if ( i == "enablecollision" ) SetSolid( true );
	}
}

/// <summary>prop_dynamic with animations: moves one child per bone through the model's own sequences (converted from the .mdl).</summary>
public class MpPrtAnimProp : MpPrtEntity
{
	[Property] public string Parents { get; set; } = "";
	[Property, TextArea] public string Animations { get; set; } = "";
	[Property] public string DefaultAnimation { get; set; } = "";
	[Property, TextArea] public string OnAnimationDone { get; set; } = "";

	List<string> names;
	List<float> fps;
	List<bool> loops;
	List<int> frameCounts;
	List<float[]> data;
	int[] parent;
	int boneCount;
	List<GameObject> parts = new List<GameObject>();
	List<int> partBones = new List<int>();
	Vector3[] wp;
	Rotation[] wr;

	int current = -1;
	float startTime;
	bool doneFired;
	bool hidden;
	// at the end of an animation that doesn't repeat, such as a closed door
	bool still;

	protected override bool Busy() { return current >= 0 && !still; }

	void Parse()
	{
		names = new List<string>(); fps = new List<float>(); loops = new List<bool>(); frameCounts = new List<int>(); data = new List<float[]>();
		string[] ps = Parents.Split( ',' );
		boneCount = ps.Length;
		parent = new int[boneCount];
		for ( int i = 0; i < boneCount; i++ ) { int v = -1; int.TryParse( ps[i], out v ); parent[i] = v; }
		wp = new Vector3[boneCount];
		wr = new Rotation[boneCount];
		string[] seqs = Animations.Split( '|' );
		for ( int i = 0; i < seqs.Length; i++ )
		{
			string[] f = seqs[i].Split( ';' );
			if ( f.Length < 5 ) continue;
			names.Add( f[0] );
			fps.Add( Num( f[1] ) );
			loops.Add( f[2] == "1" );
			int n = 1; int.TryParse( f[3], out n );
			frameCounts.Add( n );
			string[] vals = f[4].Split( ',' );
			float[] arr = new float[vals.Length];
			for ( int k = 0; k < vals.Length; k++ ) arr[k] = Num( vals[k] );
			data.Add( arr );
		}
		foreach ( GameObject c in GameObject.Children )
		{
			if ( !c.Name.StartsWith( "bone_" ) ) continue;
			int b = -1;
			if ( int.TryParse( c.Name.Substring( 5 ), out b ) && b < boneCount ) { parts.Add( c ); partBones.Add( b ); }
		}
	}

	static float Num( string s )
	{
		float f = 0;
		float.TryParse( s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f );
		return f;
	}

	int Find( string name )
	{
		for ( int i = 0; i < names.Count; i++ ) if ( names[i].ToLower() == name.ToLower() ) return i;
		return -1;
	}

	void Play( string name )
	{
		int i = Find( name );
		Log.Info( "MapPorter: " + TargetName + " plays " + name + (i < 0 ? " (no such animation)" : "") );
		if ( i < 0 ) return;
		current = i;
		startTime = Time.Now;
		doneFired = false;
		still = false;
	}

	protected override void Tick()
	{
		if ( names == null ) Parse();
		if ( current < 0 ) { Play( DefaultAnimation ); if ( current < 0 ) return; }
		int frames = frameCounts[current];
		float t = (Time.Now - startTime) * fps[current];
		bool finished = false;
		if ( loops[current] && frames > 1 ) t = t % (frames - 1);
		else if ( t >= frames - 1 ) { t = frames - 1; finished = true; }
		Pose( current, t );
		if ( finished && !doneFired )
		{
			doneFired = true;
			Fire( OnAnimationDone, null );
			if ( names[current].ToLower() != DefaultAnimation.ToLower() ) Play( DefaultAnimation );
		}
		if ( doneFired ) still = true;
	}

	void Pose( int seq, float t )
	{
		float[] d = data[seq];
		int frames = frameCounts[seq];
		int f0 = (int)t;
		if ( f0 > frames - 1 ) f0 = frames - 1;
		int f1 = f0 + 1;
		if ( f1 > frames - 1 ) f1 = loops[seq] ? 0 : frames - 1;
		float a = t - f0;
		for ( int b = 0; b < boneCount; b++ )
		{
			int o0 = (f0 * boneCount + b) * 7;
			int o1 = (f1 * boneCount + b) * 7;
			if ( o1 + 6 >= d.Length || o0 + 6 >= d.Length ) return;
			Vector3 p = Vector3.Lerp( new Vector3( d[o0], d[o0 + 1], d[o0 + 2] ), new Vector3( d[o1], d[o1 + 1], d[o1 + 2] ), a );
			Rotation r = Rotation.Slerp( new Rotation( d[o0 + 3], d[o0 + 4], d[o0 + 5], d[o0 + 6] ), new Rotation( d[o1 + 3], d[o1 + 4], d[o1 + 5], d[o1 + 6] ), a );
			int par = parent[b];
			if ( par >= 0 && par < b ) { wr[b] = wr[par] * r; wp[b] = wp[par] + wr[par] * p; }
			else { wr[b] = r; wp[b] = p; }
		}
		for ( int i = 0; i < parts.Count; i++ )
		{
			parts[i].LocalPosition = wp[partBones[i]];
			parts[i].LocalRotation = wr[partBones[i]];
		}
	}

	void SetVisible( bool on )
	{
		hidden = !on;
		foreach ( ModelRenderer r in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = on;
		foreach ( Collider c in GameObject.Components.GetAll<Collider>( FindMode.EverythingInSelfAndDescendants ) ) c.Enabled = on;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		if ( names == null ) Parse();
		string i = input.ToLower();
		string p = param.Trim();
		if ( i == "setanimation" ) Play( p );
		else if ( i == "setanimationnoreset" ) { if ( current < 0 || names[current].ToLower() != p.ToLower() ) Play( p ); }
		else if ( i == "setdefaultanimation" )
		{
			DefaultAnimation = p;
			// an idle that is already done (or looping) moves on to the new default
			if ( current < 0 || doneFired || loops[current] ) Play( p );
		}
		else if ( i == "enable" || i == "turnon" ) SetVisible( true );
		else if ( i == "disable" || i == "turnoff" ) SetVisible( false );
	}
}

/// <summary>env_fog_controller: one fog of the map. SetFogController on a player switches to the named one.</summary>
public class MpPrtFog : MpPrtEntity
{
	/// <summary>Whether this controller has fog at all (fogenable); one without fog switches fog off.</summary>
	[Property] public bool FogOn { get; set; } = true;

	public static void Activate( Scene scene, string name )
	{
		string n = name.Trim().ToLower();
		bool found = false;
		foreach ( MpPrtFog f in scene.GetAllComponents<MpPrtFog>() ) if ( f.TargetName.ToLower() == n ) found = true;
		if ( !found ) return;
		foreach ( MpPrtFog f in scene.GetAllComponents<MpPrtFog>() )
		{
			Fog fog = f.GameObject.Components.Get<Fog>( FindMode.EverythingInSelf );
			if ( fog != null ) fog.Enabled = f.TargetName.ToLower() == n && f.FogOn;
		}
	}
}

/// <summary>color_correction: a colour lookup table over the whole screen, switched by Enable/Disable and fading with
/// distance between its falloff radii (C_ColorCorrection). MpPrtColorGrade draws it.</summary>
public class MpPrtColorCorrection : MpPrtEntity
{
	[Property] public string TablePath { get; set; } = "";
	[Property] public float MinFalloff { get; set; } = -1;
	[Property] public float MaxFalloff { get; set; } = -1;
	[Property] public float MaxWeight { get; set; } = 1;
	[Property] public float FadeIn { get; set; }
	[Property] public float FadeOut { get; set; }
	[Property] public bool StartDisabled { get; set; }

	bool switched;
	bool on;
	float from;
	float switchTime;

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i != "enable" && i != "disable" ) return;
		from = Level();
		switchTime = Time.Now;
		on = i == "enable";
		switched = true;
	}

	/// <summary>How far on it is, 0 to 1: fades over its fade in or fade out time once switched.</summary>
	float Level()
	{
		if ( !switched ) return StartDisabled ? 0 : 1;
		float target = on ? 1 : 0;
		float d = on ? FadeIn : FadeOut;
		if ( d <= 0 ) return target;
		float t = (Time.Now - switchTime) / d;
		if ( t >= 1 ) return target;
		return from + (target - from) * t;
	}

	public float Weight( Vector3 eye )
	{
		float w = Level() * MaxWeight;
		if ( MinFalloff != -1 && MaxFalloff != -1 && MinFalloff != MaxFalloff )
		{
			float t = (Vector3.DistanceBetween( eye, WorldPosition ) - MinFalloff) / (MaxFalloff - MinFalloff);
			if ( t < 0 ) t = 0;
			if ( t > 1 ) t = 1;
			w *= 1 - t;
		}
		return w;
	}
}

/// <summary>A func_areaportalwindow's window brush: a cheap stand-in for the room behind it. As in Source
/// (C_FuncAreaPortalWindow::GetDistanceBlend) its opacity follows the distance to it: TranslucencyLimit up to FadeStart,
/// rising to fully solid at FadeEnd. At zero it isn't drawn at all.</summary>
public class MpPrtFadeBrush : Component
{
	[Property] public float FadeStart { get; set; } = 128;
	[Property] public float FadeEnd { get; set; } = 512;
	[Property] public float TranslucencyLimit { get; set; } = 0;
	/// <summary>The brush's own name, which the window's areaportal has as its target.</summary>
	[Property] public string TargetName { get; set; } = "";
	/// <summary>The brush's box, from where it stands. MapPorter writes it: s&box only knows the box of what is solid.</summary>
	[Property] public Vector3 BoxMins { get; set; }
	[Property] public Vector3 BoxMaxs { get; set; }
	/// <summary>Whether it is part see-through right now.</summary>
	public bool Fading;
	float alpha = -1;
	// its pieces, each a mesh or (drawn with GMod's own light) a model
	List<MeshComponent> drawn;
	List<ModelRenderer> models;
	List<Color> tints;
	bool hasBlend;
	// its box, from where it stands
	BBox box;
	bool near;
	/// <summary>A window's stand-in often lies exactly on the walls behind it, and which of the two shows would change from pixel
	/// to pixel. So it is drawn a thousandth nearer to the eye and that much smaller, which looks the same but is always in front.</summary>
	void Nearer( Vector3 eye, bool shown )
	{
		if ( !shown && !near ) return;
		near = shown;
		Vector3 at = GameObject.WorldPosition;
		for ( int i = 0; i < drawn.Count; i++ )
		{
			GameObject go = drawn[i] != null ? drawn[i].GameObject : models[i].GameObject;
			if ( go == GameObject || (drawn[i] != null && drawn[i].Collision != MeshComponent.CollisionType.None) ) continue;
			go.WorldPosition = shown ? at + (eye - at) * 0.001f : at;
			go.LocalScale = shown ? new Vector3( 0.999f, 0.999f, 0.999f ) : Vector3.One;
		}
	}

	/// <summary>How far the eye is from the brush. In Source the window takes over its brush's model, so the areaportal closes by
	/// this same distance (CFuncAreaPortalWindow::UpdateVisibility): the room is hidden exactly when its stand-in is solid.</summary>
	public float Distance( Vector3 eye )
	{
		Look();
		BBox b = box.Translate( GameObject.WorldPosition );
		Vector3 p = new Vector3( Math.Clamp( eye.x, b.Mins.x, b.Maxs.x ), Math.Clamp( eye.y, b.Mins.y, b.Maxs.y ), Math.Clamp( eye.z, b.Mins.z, b.Maxs.z ) );
		return eye.Distance( p );
	}

	void Look()
	{
		if ( drawn == null )
		{
			box = new BBox( BoxMins, BoxMaxs );
			drawn = new List<MeshComponent>();
			models = new List<ModelRenderer>();
			tints = new List<Color>();
			foreach ( ModelRenderer r in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) )
			{
				drawn.Add( null );
				models.Add( r );
				tints.Add( r.Tint );
				if ( r.GameObject.Name == "fade_blend" ) hasBlend = true;
			}
			foreach ( MeshComponent m in GameObject.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ) )
				if ( m.RenderType != ModelRenderer.ShadowRenderType.Off && !m.HideInGame )
				{
					drawn.Add( m );
					models.Add( null );
					tints.Add( m.Color );
					if ( m.GameObject.Name == "fade_blend" ) hasBlend = true;
				}
		}
	}

	protected override void OnUpdate()
	{
		CameraComponent cam = Scene.Camera;
		if ( cam == null ) return;
		Vector3 c = cam.WorldPosition;
		float d = Distance( c );
		float a = FadeEnd > FadeStart ? TranslucencyLimit + (d - FadeStart) / (FadeEnd - FadeStart) * (1 - TranslucencyLimit) : (d >= FadeEnd ? 1 : TranslucencyLimit);
		a = Math.Clamp( a, Math.Clamp( TranslucencyLimit, 0, 1 ), 1 );
		Nearer( c, a > 0.002f );
		Fading = a > 0.002f && a < 1;
		if ( a == alpha || (Math.Abs( a - alpha ) < 0.002f && a > 0 && a < 1) ) return;
		alpha = a;
		for ( int i = 0; i < drawn.Count; i++ )
		{
			// ShadowsOnly keeps it out of the game view (Off only stops its shadows); the tint's alpha fades the rest
			// while it fades, only its see-through copy is drawn: s&box fades a solid material by leaving out pixels
			string piece = drawn[i] != null ? drawn[i].GameObject.Name : models[i].GameObject.Name;
			bool shown = a > 0.002f && (!hasBlend || (piece == "fade_blend") == (a < 1));
			ModelRenderer.ShadowRenderType type = shown ? ModelRenderer.ShadowRenderType.On : ModelRenderer.ShadowRenderType.ShadowsOnly;
			Color t = tints[i];
			Color c2 = new Color( t.r, t.g, t.b, t.a * a );
			if ( drawn[i] != null ) { drawn[i].RenderType = type; drawn[i].Color = c2; }
			else { models[i].RenderType = type; models[i].Tint = c2; }
		}
	}
}

/// <summary>Something see-through right in front of a window's stand-in, such as the force field across a hangar door. While the
/// stand-in fades, its copy is drawn instead, which looks the same but has a box around the stand-in too: s&box draws see-through
/// things from far to near by the nearest point of their boxes, so the stand-in can't cover it.</summary>
public class MpPrtInFront : Component
{
	[Property] public string StandIns { get; set; } = "";
	List<MpPrtFadeBrush> behind;
	bool swapped;

	protected override void OnUpdate()
	{
		if ( behind == null )
		{
			behind = new List<MpPrtFadeBrush>();
			string names = ";" + StandIns + ";";
			foreach ( MpPrtFadeBrush f in Scene.GetAllComponents<MpPrtFadeBrush>() ) if ( names.Contains( ";" + f.TargetName + ";" ) ) behind.Add( f );
		}
		bool fading = false;
		for ( int i = 0; i < behind.Count; i++ ) if ( behind[i].IsValid && behind[i].Fading ) fading = true;
		if ( fading == swapped ) return;
		swapped = fading;
		foreach ( MeshComponent m in GameObject.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ) )
		{
			if ( m.GameObject.Name == "faces" ) m.RenderType = fading ? ModelRenderer.ShadowRenderType.ShadowsOnly : ModelRenderer.ShadowRenderType.On;
			else if ( m.GameObject.Name == "in_front" ) m.RenderType = fading ? ModelRenderer.ShadowRenderType.On : ModelRenderer.ShadowRenderType.ShadowsOnly;
		}
		foreach ( ModelRenderer r in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) )
		{
			if ( r.GameObject.Name == "faces" ) r.RenderType = fading ? ModelRenderer.ShadowRenderType.ShadowsOnly : ModelRenderer.ShadowRenderType.On;
			else if ( r.GameObject.Name == "in_front" ) r.RenderType = fading ? ModelRenderer.ShadowRenderType.On : ModelRenderer.ShadowRenderType.ShadowsOnly;
		}
	}
}

/// <summary>path_track: one corner of a train's path. Trains move from corner to corner and fire OnPass at each.</summary>
public class MpPrtPathTrack : MpPrtEntity
{
	[Property] public string Next { get; set; } = "";
	[Property] public string AltPath { get; set; } = "";
	[Property] public float Speed { get; set; } = 0;
	[Property] public bool Disabled { get; set; } = false;
	[Property] public bool FireOnce { get; set; } = false;
	[Property] public bool Teleport { get; set; } = false;
	/// <summary>Which way a train that blends its facing looks here: 0 fixed and 1 along the path, 2 the way this corner itself is turned.</summary>
	[Property] public int OrientationType { get; set; } = 1;
	[Property, TextArea] public string OnPass { get; set; } = "";
	[Property, TextArea] public string OnTeleport { get; set; } = "";

	bool useAlt;
	bool fired;

	public MpPrtPathTrack NextNode()
	{
		string n = Next;
		if ( useAlt && AltPath != "" ) n = AltPath;
		return FindEntity( Scene, n ) as MpPrtPathTrack;
	}

	public MpPrtPathTrack PrevNode()
	{
		foreach ( MpPrtPathTrack p in Scene.GetAllComponents<MpPrtPathTrack>() )
			if ( p != this && p.NextNode() == this ) return p;
		return null;
	}

	public MpPrtPathTrack Neighbour( bool forward ) { return forward ? NextNode() : PrevNode(); }

	/// <summary>The way a train travelling the given way faces at this corner (Source's CPathTrack::GetOrientation).</summary>
	public Angles Facing( bool forward )
	{
		if ( OrientationType == 2 ) return WorldRotation.Angles();
		MpPrtPathTrack from = this;
		MpPrtPathTrack to = Neighbour( forward );
		if ( to == null ) { from = Neighbour( !forward ); to = this; }
		if ( from == null ) return WorldRotation.Angles();
		return AnglesOf( to.WorldPosition - from.WorldPosition );
	}

	/// <summary>The angles that look along a direction (Source's VectorAngles): straight up and down keep yaw 0.</summary>
	public static Angles AnglesOf( Vector3 d )
	{
		if ( d.x == 0 && d.y == 0 ) return new Angles( d.z > 0 ? -90 : 90, 0, 0 );
		float flat = MathF.Sqrt( d.x * d.x + d.y * d.y );
		return new Angles( MathF.Atan2( -d.z, flat ) * 180 / MathF.PI, MathF.Atan2( d.y, d.x ) * 180 / MathF.PI, 0 );
	}

	public void Passed( GameObject train )
	{
		if ( FireOnce && fired ) return;
		fired = true;
		Fire( OnPass, train );
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "enablepath" ) Disabled = false;
		else if ( i == "disablepath" ) Disabled = true;
		else if ( i == "togglepath" ) Disabled = !Disabled;
		else if ( i == "enablealternatepath" ) useAlt = true;
		else if ( i == "disablealternatepath" ) useAlt = false;
		else if ( i == "togglealternatepath" ) useAlt = !useAlt;
	}
}

/// <summary>func_tanktrain / func_tracktrain: rides along its path_track chain, carrying everything parented to it (an
/// elevator, a lift, a shuttle), and turns to follow the path as Source's CFuncTrackTrain does.</summary>
public class MpPrtTrain : MpPrtEntity
{
	[Property] public string FirstPath { get; set; } = "";
	[Property] public float MaxSpeed { get; set; } = 100;
	[Property] public float InitialSpeed { get; set; } = 0;
	[Property] public float Height { get; set; } = 0;
	/// <summary>Never turns ("Fixed Orientation").</summary>
	[Property] public bool FixedOrientation { get; set; } = true;
	/// <summary>Turns left and right only ("No Pitch").</summary>
	[Property] public bool NoPitch { get; set; }
	/// <summary>Nobody drives it: the corners it passes set its speed ("No User Control").</summary>
	[Property] public bool NoControl { get; set; } = true;
	/// <summary>How it turns: 0 only when placed, 1 toward the path ahead, 2 blending evenly from corner to corner, 3 the same with a soft start and end.</summary>
	[Property] public int OrientationType { get; set; } = 1;
	/// <summary>How its speed changes: 0 at each corner, 1 blending evenly from corner to corner, 2 the same with a soft start and end.</summary>
	[Property] public int VelocityType { get; set; } = 0;
	/// <summary>The distance between its wheels: how far ahead on the path it looks.</summary>
	[Property] public float Wheels { get; set; } = 0;
	/// <summary>How far it leans into turns, in degrees.</summary>
	[Property] public float Bank { get; set; } = 0;
	[Property, TextArea] public string OnTrainStart { get; set; } = "";
	[Property, TextArea] public string OnNext { get; set; } = "";
	[Property] public string StartSound { get; set; } = "";
	[Property] public string MoveSound { get; set; } = "";
	[Property] public string StopSound { get; set; } = "";

	MpPrtPathTrack current;
	MpPrtPathTrack goal;
	bool ready;
	bool moving;
	bool forward = true;
	float speed;

	void Init()
	{
		ready = true;
		current = FindEntity( Scene, FirstPath ) as MpPrtPathTrack;
		if ( current == null ) return;
		WorldPosition = current.WorldPosition + Vector3.Up * Height;
		if ( !FixedOrientation )
		{
			Angles a = MpPrtPathTrack.AnglesOf( Ahead( current, current.WorldPosition, Wheels * WorldScale.x, true ) - current.WorldPosition );
			if ( NoPitch ) a.pitch = 0;
			WorldRotation = a.ToRotation();
		}
		goal = current.NextNode();
		if ( goal == null ) goal = current;
		speed = MathF.Abs( InitialSpeed );
		forward = InitialSpeed >= 0;
		if ( speed > 0 ) Begin();
	}

	/// <summary>The spot a distance ahead along the path; past the end of the line, straight on (Source's CPathTrack::LookAhead).</summary>
	static Vector3 Ahead( MpPrtPathTrack node, Vector3 pos, float dist, bool fwd )
	{
		for ( int i = 0; i < 64 && dist > 0; i++ )
		{
			MpPrtPathTrack n = node.Neighbour( fwd );
			if ( n == null )
			{
				MpPrtPathTrack p = node.Neighbour( !fwd );
				return p == null ? pos : node.WorldPosition + (node.WorldPosition - p.WorldPosition).Normal * dist;
			}
			Vector3 d = n.WorldPosition - pos;
			float length = d.Length;
			if ( length > dist ) return pos + d * (dist / length);
			dist -= length;
			pos = n.WorldPosition;
			node = n;
		}
		return pos;
	}

	static float AngleDistance( float to, float from )
	{
		float d = (to - from) % 360;
		if ( d > 180 ) d -= 360;
		if ( d < -180 ) d += 360;
		return d;
	}

	static float Toward( float to, float from, float step ) { return Math.Clamp( AngleDistance( to, from ), -step, step ); }

	/// <summary>How far along the stretch between the two corners it is, 0 to 1.</summary>
	float Along( bool soft )
	{
		float length = (goal.WorldPosition - current.WorldPosition).Length;
		if ( length <= 0 ) return 0;
		float p = Math.Clamp( (WorldPosition - Vector3.Up * Height - current.WorldPosition).Length / length, 0, 1 );
		return soft ? p * p * (3 - 2 * p) : p;
	}

	/// <summary>Source's UpdateTrainVelocity: between two corners the speed blends from one's to the other's.</summary>
	void UpdateSpeed()
	{
		if ( VelocityType == 0 || goal == current ) return;
		float from = current.Speed != 0 ? current.Speed : speed;
		float to = goal.Speed != 0 ? goal.Speed : from;
		float p = Along( VelocityType == 2 );
		// from a corner without a speed of its own Source blends again from the present speed every tick (66 a second)
		if ( current.Speed == 0 && to != from ) speed = to + (from - to) * MathF.Pow( 1 - p, Time.Delta * 66.67f );
		else speed = from + (to - from) * p;
	}

	/// <summary>Source's UpdateTrainOrientation: toward the path ahead, or blending from corner to corner.</summary>
	void Turn()
	{
		if ( FixedOrientation || OrientationType == 0 || Time.Delta <= 0 ) return;
		Angles now = WorldRotation.Angles();
		Angles want = now;
		if ( OrientationType == 1 )
		{
			Vector3 at = WorldPosition - Vector3.Up * Height;
			Vector3 d = Ahead( current, at, (Wheels > 0 ? Wheels : 100) * WorldScale.x, forward ) - at;
			if ( !forward ) d = d * -1;
			if ( d.x != 0 || d.y != 0 ) want = MpPrtPathTrack.AnglesOf( d );
		}
		else
		{
			Angles a = current.Facing( forward );
			Angles b = goal != current ? goal.Facing( forward ) : a;
			if ( NoPitch ) b.pitch = a.pitch;
			want = Rotation.Slerp( a.ToRotation(), b.ToRotation(), Along( OrientationType == 3 ) ).Angles();
		}
		float pitch = NoPitch ? 0 : AngleDistance( want.pitch, now.pitch );
		float yaw = AngleDistance( want.yaw, now.yaw );
		float roll = 0;
		if ( Bank != 0 )
		{
			float rate = yaw / Time.Delta;
			if ( rate < -5 ) roll = Toward( -Bank, now.roll, Bank * 2 );
			else if ( rate > 5 ) roll = Toward( Bank, now.roll, Bank * 2 );
			else roll = Toward( 0, now.roll, Bank * 4 ) * 4;
			roll = roll * Math.Min( Time.Delta, 0.25f );
		}
		if ( pitch == 0 && yaw == 0 && roll == 0 ) return;
		WorldRotation = new Angles( now.pitch + pitch, now.yaw + yaw, now.roll + roll ).ToRotation();
	}

	/// <summary>Puts it at a corner at once, facing the way the path goes there.</summary>
	void PlaceAt( MpPrtPathTrack node )
	{
		WorldPosition = node.WorldPosition + Vector3.Up * Height;
		if ( FixedOrientation || Wheels <= 0 ) return;
		Angles a = node.Facing( forward );
		if ( NoPitch ) a.pitch = WorldRotation.Angles().pitch;
		WorldRotation = a.ToRotation();
	}

	void Begin()
	{
		if ( current == null || speed <= 0 ) return;
		if ( !moving )
		{
			if ( MoveSound != "" ) PlaySound( MoveSound ); else PlaySound( StartSound );
			Fire( OnTrainStart, GameObject );
		}
		moving = true;
	}

	void Halt()
	{
		if ( !moving ) return;
		moving = false;
		StopMoveSound();
		PlaySound( StopSound );
	}

	/// <summary>Points the train the given way: between two corners it turns back toward the one it left.</summary>
	void Face( bool fwd )
	{
		if ( current == null ) return;
		if ( fwd != forward )
		{
			forward = fwd;
			if ( goal != null && goal != current ) { MpPrtPathTrack t = goal; goal = current; current = t; return; }
		}
		if ( goal == null || goal == current )
		{
			MpPrtPathTrack n = forward ? current.NextNode() : current.PrevNode();
			// at the end of the line: head for the last corner, which logic may have moved
			goal = n != null && !n.Disabled ? n : current;
		}
	}

	protected override bool Busy() { return moving; }

	protected override void Tick()
	{
		if ( IsProxy ) return;
		if ( !ready ) Init();
		if ( !moving || goal == null ) return;
		Vector3 target = goal.WorldPosition + Vector3.Up * Height;
		Vector3 delta = target - WorldPosition;
		float dist = delta.Length;
		UpdateSpeed();
		// a train in the 3D skybox is scaled up with it: its speed too
		float step = speed * WorldScale.x * Time.Delta;
		if ( dist > step && dist > 0.01f ) { WorldPosition = WorldPosition + delta * (step / dist); Turn(); return; }
		WorldPosition = target;
		MpPrtPathTrack at = goal;
		current = at;
		if ( NoControl && at.Speed > 0 ) speed = at.Speed;
		at.Passed( GameObject );
		Fire( OnNext, GameObject );
		MpPrtPathTrack n = forward ? at.NextNode() : at.PrevNode();
		if ( n == null || n.Disabled ) { goal = at; Halt(); return; }
		goal = n;
		if ( n.Teleport ) PlaceAt( n ); else Turn();
	}

	static float Num( string s )
	{
		float f = 0;
		float.TryParse( s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f );
		return f;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		if ( !ready ) Init();
		string i = input.ToLower();
		if ( i == "startforward" ) { speed = MaxSpeed; Face( true ); Begin(); }
		else if ( i == "startbackward" ) { speed = MaxSpeed; Face( false ); Begin(); }
		else if ( i == "stop" ) Halt();
		else if ( i == "toggle" ) { if ( moving ) Halt(); else { speed = MaxSpeed; Face( forward ); Begin(); } }
		else if ( i == "resume" ) { if ( speed <= 0 ) speed = MaxSpeed; Face( forward ); Begin(); }
		else if ( i == "reverse" ) { Face( !forward ); }
		else if ( i == "setspeed" || i == "setspeeddir" || i == "setspeedreal" || i == "setspeeddiraccel" )
		{
			float v = Num( param );
			speed = i == "setspeedreal" ? MathF.Abs( v ) : MathF.Abs( v ) * MaxSpeed;
			if ( i != "setspeed" && i != "setspeedreal" && v != 0 ) Face( v > 0 );
			else Face( forward );
			if ( speed > 0 ) Begin(); else Halt();
		}
		else if ( i == "teleporttopathtrack" || i == "moveto" || i == "movetopathnode" )
		{
			MpPrtPathTrack p = FindEntity( Scene, param.Trim() ) as MpPrtPathTrack;
			if ( p == null ) return;
			if ( i == "teleporttopathtrack" ) { PlaceAt( p ); current = p; goal = forward ? p.NextNode() : p.PrevNode(); if ( goal == null ) goal = p; }
			else { goal = p; speed = MaxSpeed; Begin(); }
		}
	}
}

/// <summary>logic_measure_movement: copies how one object moves relative to a reference onto another (often a path corner, to steer a train).</summary>
public class MpPrtMeasureMovement : MpPrtEntity
{
	[Property] public string MeasureTarget { get; set; } = "";
	[Property] public string MeasureReference { get; set; } = "";
	[Property] public string Target { get; set; } = "";
	[Property] public string TargetReference { get; set; } = "";
	[Property] public float TargetScale { get; set; } = 1;
	[Property] public int MeasureType { get; set; } = 0;

	bool disabled;

	protected override bool Busy() { return !disabled; }

	GameObject Resolve( string name )
	{
		if ( name == null || name == "" ) return null;
		string n = name.ToLower();
		if ( n == "!player" ) { foreach ( PlayerController p in Scene.GetAllComponents<PlayerController>() ) return p.GameObject; return null; }
		MpPrtEntity e = FindEntity( Scene, name );
		if ( e != null ) return e.GameObject;
		GameObject a = null;
		if ( Aliases.TryGetValue( n, out a ) ) return a;
		return null;
	}

	protected override void Tick()
	{
		if ( IsProxy || disabled ) return;
		GameObject m = Resolve( MeasureTarget );
		GameObject mr = Resolve( MeasureReference );
		GameObject t = Resolve( Target );
		GameObject tr = Resolve( TargetReference );
		if ( m == null || mr == null || t == null || tr == null ) return;
		Rotation inv = mr.WorldRotation.Inverse;
		Vector3 local = (inv * (m.WorldPosition - mr.WorldPosition)) * TargetScale;
		t.WorldPosition = tr.WorldPosition + tr.WorldRotation * local;
		t.WorldRotation = tr.WorldRotation * (inv * m.WorldRotation);
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		string v = param.Trim();
		if ( i == "setmeasuretarget" ) MeasureTarget = v;
		else if ( i == "setmeasurereference" ) MeasureReference = v;
		else if ( i == "settarget" ) Target = v;
		else if ( i == "settargetreference" ) TargetReference = v;
		else if ( i == "settargetscale" ) { float f = 1; float.TryParse( v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f ); TargetScale = f; }
		else if ( i == "enable" ) disabled = false;
		else if ( i == "disable" ) disabled = true;
	}
}

/// <summary>ambient_generic: a sound the map plays, stops or toggles by outputs (or that plays from the start).</summary>
public class MpPrtSound : MpPrtEntity
{
	[Property] public string Sound { get; set; } = "";
	[Property] public float Radius { get; set; } = 1250;
	[Property] public float Volume { get; set; } = 1;
	[Property] public bool Everywhere { get; set; }
	[Property] public bool StartSilent { get; set; }
	[Property] public bool Once { get; set; }

	SoundHandle handle;
	bool started;

	protected override void Tick()
	{
		if ( started ) return;
		started = true;
		if ( !StartSilent ) Play();
	}

	void Play()
	{
		Stop();
		if ( Sound == null || Sound == "" ) return;
		handle = Everywhere ? Sandbox.Sound.Play( Sound ) : Sandbox.Sound.Play( Sound, WorldPosition );
		if ( handle == null ) return;
		handle.Volume = Volume;
		if ( !Everywhere ) handle.Distance = Radius;
	}

	void Stop()
	{
		if ( handle == null ) return;
		handle.Stop( 0.1f );
		handle = null;
	}

	bool Playing()
	{
		return handle != null && handle.IsPlaying;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "playsound" ) Play();
		else if ( i == "stopsound" ) Stop();
		else if ( i == "togglesound" ) { if ( Playing() ) Stop(); else Play(); }
		else if ( i == "volume" )
		{
			float v = 0;
			if ( float.TryParse( param.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v ) )
			{
				Volume = v / 10f;
				if ( handle != null ) handle.Volume = Volume;
			}
		}
	}

	protected override void OnDestroy()
	{
		Stop();
	}
}

/// <summary>env_fade: fades the screen to a colour (or from it), holds, then clears.</summary>
public class MpPrtFade : MpPrtEntity
{
	[Property] public Color FadeColor { get; set; } = Color.Black;
	[Property] public float Duration { get; set; } = 2;
	[Property] public float HoldTime { get; set; }
	[Property] public bool FadeFrom { get; set; }
	[Property] public bool StayOut { get; set; }

	float startTime = -1;

	public override void HandleInput( string input, string param, GameObject activator )
	{
		if ( input.ToLower() == "fade" ) startTime = Time.Now;
	}

	/// <summary>How dark this fade makes the screen right now (0 to 1).</summary>
	public float Alpha()
	{
		if ( startTime < 0 ) return 0;
		float t = Time.Now - startTime;
		float d = Duration > 0.001f ? Duration : 0.001f;
		float a;
		if ( FadeFrom )
		{
			// starts at the colour, holds, then clears over the duration
			if ( t < HoldTime ) a = 1;
			else a = 1 - (t - HoldTime) / d;
		}
		// fades to the colour over the duration, holds, then clears (or stays)
		else if ( t < d ) a = t / d;
		else a = StayOut || t < d + HoldTime ? 1 : 0;
		return a > 0 ? a * FadeColor.a : 0;
	}

	ColorAdjustments adjust;

	// several fades can overlap (a fade out, then a fade in started before it ends): the first one in the scene
	// draws the darkest of them all, through one colour adjustment on the camera
	protected override void OnUpdate()
	{
		if ( Scene.IsEditor ) return;
		MpPrtFade first = null;
		float a = 0;
		foreach ( MpPrtFade f in Scene.GetAllComponents<MpPrtFade>() )
		{
			if ( first == null ) first = f;
			float fa = f.Alpha();
			if ( fa > a ) a = fa;
		}
		if ( first != this ) return;
		CameraComponent cam = Scene.Camera;
		if ( a <= 0 || cam == null )
		{
			if ( adjust != null ) { adjust.Destroy(); adjust = null; }
			return;
		}
		if ( adjust == null || !adjust.IsValid )
		{
			adjust = cam.GameObject.Components.Create<ColorAdjustments>();
			adjust.Saturation = 1;
			adjust.Contrast = 1;
			adjust.HueRotate = 0;
		}
		adjust.Blend = 1;
		adjust.Brightness = 1 - a;
	}
}

/// <summary>A named light the map switches (light, light_spot with TurnOn/TurnOff). GMod keeps its light apart, in a light
/// style of its own. One that starts on is in the map's light (Style says which), and is taken out of that when it is
/// turned off; one that starts off is a realtime light.</summary>
public class MpPrtLight : MpPrtEntity
{
	[Property] public bool StartOn { get; set; } = true;
	/// <summary>The light style it is in the map's light with, 0 for a realtime light.</summary>
	[Property] public int Style { get; set; }
	[Property] public string Folder { get; set; } = "";
	[Property] public string Stamp { get; set; } = "";

	bool started;
	bool on = true;
	readonly List<MpPrtAmbientProbes> probes = new List<MpPrtAmbientProbes>();

	protected override void Tick()
	{
		if ( started ) return;
		started = true;
		if ( Style != 0 )
		{
			MpPrtGmodData data = MpPrtGmodData.Of( Folder, Stamp );
			if ( data != null ) data.Prepare( Style );
			foreach ( MpPrtAmbientProbes p in Scene.GetAllComponents<MpPrtAmbientProbes>() ) if ( p.Has( Style ) ) probes.Add( p );
			SwitchMap( on );
		}
		Set( StartOn );
	}

	void Set( bool v )
	{
		if ( started && Style != 0 && v == on ) return;
		on = v;
		foreach ( Light l in GameObject.Components.GetAll<Light>( FindMode.EverythingInSelf ) ) l.Enabled = v;
		if ( Style == 0 ) return;
		SwitchMap( v );
		foreach ( MpPrtAmbientProbes p in probes ) if ( p.IsValid ) p.Switch( Style, v );
	}

	void SwitchMap( bool v )
	{
		MpPrtGmodData data = MpPrtGmodData.Of( Folder, Stamp );
		if ( data != null ) data.Switch( Style, v );
	}

	/// <summary>The editor draws from the same data: it gets the light back when the game stops.</summary>
	protected override void OnDestroy()
	{
		if ( started && Style != 0 && on != StartOn ) SwitchMap( StartOn );
		base.OnDestroy();
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		Tick();
		string i = input.ToLower();
		if ( i == "turnon" ) Set( true );
		else if ( i == "turnoff" ) Set( false );
		else if ( i == "toggle" ) Set( !on );
	}
}

/// <summary>func_useableladder's ends: a climbing player who reaches the top (or bottom) is moved to the nearest
/// info_ladder_dismount there, as Source does, instead of having to scramble off the ladder trigger.</summary>
public class MpPrtLadder : Component
{
	[Property] public Vector3 Top { get; set; }
	[Property] public Vector3 Bottom { get; set; }
	[Property] public string Dismounts { get; set; } = "";

	List<Vector3> points;

	MpPrtWorld world;

	protected override void OnStart()
	{
		if ( Scene.IsEditor ) return;
		world = MpPrtWorld.Of( Scene );
		world.Add( this );
	}

	protected override void OnDisabled()
	{
		if ( world != null && world.IsValid ) world.Remove( this );
	}

	/// <summary>One step while somebody is climbing.</summary>
	public void Step( List<PlayerController> players )
	{
		if ( points == null )
		{
			points = new List<Vector3>();
			string[] parts = Dismounts.Split( ';' );
			for ( int i = 0; i < parts.Length; i++ )
			{
				string[] c = parts[i].Split( ',' );
				if ( c.Length < 3 ) continue;
				float x = 0, y = 0, z = 0;
				float.TryParse( c[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x );
				float.TryParse( c[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out y );
				float.TryParse( c[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out z );
				points.Add( new Vector3( x, y, z ) );
			}
		}
		foreach ( PlayerController pc in players )
		{
			if ( !pc.IsValid || !pc.IsClimbing ) continue;
			Vector3 p = pc.WorldPosition;
			// on this ladder: close to its line
			Vector3 flat = new Vector3( p.x - Top.x, p.y - Top.y, 0 );
			if ( flat.Length > 48 || p.z < Bottom.z - 48 || p.z > Top.z + 72 ) continue;
			float vz = pc.Body != null ? pc.Body.Velocity.z : 0;
			Vector3 end;
			if ( p.z >= Top.z - 2 && vz > 0 ) end = Top;
			else if ( p.z <= Bottom.z + 2 && vz < 0 ) end = Bottom;
			else continue;
			// the nearest dismount point at that end
			int best = -1;
			float bestD = 160;
			for ( int i = 0; i < points.Count; i++ )
			{
				float d = points[i].Distance( end );
				// on a short ladder the other end's point can be in reach too
				if ( d > points[i].Distance( end == Top ? Bottom : Top ) ) continue;
				if ( d < bestD ) { bestD = d; best = i; }
			}
			if ( best < 0 ) continue;
			pc.WorldPosition = points[best] + Vector3.Up * 2;
			if ( pc.Body != null ) pc.Body.Velocity = Vector3.Zero;
		}
	}
}

/// <summary>env_sprite, point_spotlight, env_laser: shown and hidden by their inputs, like Source's TurnOn/ShowSprite.</summary>
public class MpPrtRenderToggle : MpPrtEntity
{
	[Property] public bool StartOn { get; set; } = true;

	bool started;
	bool on = true;

	protected override void Tick()
	{
		if ( started ) return;
		started = true;
		Set( StartOn );
	}

	void Set( bool v )
	{
		on = v;
		foreach ( SpriteRenderer r in GameObject.Components.GetAll<SpriteRenderer>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = v;
		foreach ( LineRenderer r in GameObject.Components.GetAll<LineRenderer>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = v;
		foreach ( MpPrtGlow r in GameObject.Components.GetAll<MpPrtGlow>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = v;
		foreach ( ParticleEmitter r in GameObject.Components.GetAll<ParticleEmitter>( FindMode.EverythingInSelfAndDescendants ) ) r.Enabled = v;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "turnon" || i == "showsprite" || i == "lighton" ) Set( true );
		else if ( i == "turnoff" || i == "hidesprite" || i == "lightoff" ) Set( false );
		else if ( i == "toggle" || i == "togglesprite" ) Set( !on );
	}
}

/// <summary>point_template: the entities it names are hidden at the start (unless kept) and a copy of them is spawned
/// on ForceSpawn, as Source re-creates them.</summary>
public class MpPrtTemplate : MpPrtEntity
{
	[Property] public string Templates { get; set; } = "";
	[Property] public bool KeepTemplates { get; set; }
	[Property, TextArea] public string OnEntitySpawned { get; set; } = "";

	List<GameObject> originals;

	protected override void Tick()
	{
		if ( originals != null ) return;
		originals = new List<GameObject>();
		string[] names = Templates.Split( ',' );
		for ( int n = 0; n < names.Length; n++ )
		{
			if ( names[n] == "" ) continue;
			List<MpPrtEntity> named = new List<MpPrtEntity>();
			World.Find( names[n], named );
			for ( int e = 0; e < named.Count; e++ ) if ( !originals.Contains( named[e].GameObject ) ) originals.Add( named[e].GameObject );
		}
		if ( !KeepTemplates ) for ( int k = 0; k < originals.Count; k++ ) originals[k].Enabled = false;
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		if ( input.ToLower() != "forcespawn" ) return;
		if ( originals == null ) Tick();
		for ( int k = 0; k < originals.Count; k++ )
		{
			GameObject src = originals[k];
			if ( src == null || !src.IsValid ) continue;
			GameObject copy = src.Clone( src.WorldTransform, null, true, null );
		}
		Fire( OnEntitySpawned, activator );
	}
}

/// <summary>func_areaportal / func_areaportalwindow: one areaportal of the map, open or closed. A door's portal is open
/// from the moment the door starts opening until it has fully closed (as Source's doors set it); otherwise the
/// Open / Close / Toggle inputs set it. A window's portal is open while the viewer is within FadeDist of it.</summary>
public class MpPrtAreaPortal : MpPrtEntity
{
	[Property] public int PortalKey { get; set; }
	/// <summary>The door this portal follows (its "target").</summary>
	[Property] public string Door { get; set; } = "";
	[Property] public bool StartOpen { get; set; } = true;
	/// <summary>func_areaportalwindow: the distance beyond which the window is solid and the portal closed (0 = not a window).</summary>
	[Property] public float FadeDist { get; set; }
	/// <summary>func_areaportalwindow: the name of the brush that stands in for the room behind it.</summary>
	[Property] public string Window { get; set; } = "";
	public MpPrtFadeBrush StandIn;

	bool open;
	bool started;
	List<MpPrtEntity> doors;

	protected override void OnStart() { open = StartOpen; started = true; base.OnStart(); }

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "open" ) open = true;
		else if ( i == "close" ) open = false;
		else if ( i == "toggle" ) open = !open;
		World.PortalsChanged = true;
	}

	/// <summary>Whether the portal is open now (windows are decided by MpPrtVisibility, which knows where the portal is).</summary>
	public bool IsOpen()
	{
		if ( !started ) { open = StartOpen; started = true; }
		if ( Door == "" ) return open;
		if ( doors == null )
		{
			doors = new List<MpPrtEntity>();
			List<MpPrtEntity> named = new List<MpPrtEntity>();
			World.Find( Door, named );
			for ( int e = 0; e < named.Count; e++ ) if ( named[e] is MpPrtMover || named[e] is MpPrtDoorRotating ) doors.Add( named[e] );
		}
		if ( doors.Count == 0 ) return open;
		for ( int k = 0; k < doors.Count; k++ )
		{
			MpPrtMover m = doors[k] as MpPrtMover;
			if ( m != null && (m.Position > 0.0001f || m.Goal > 0) ) return true;
			MpPrtDoorRotating r = doors[k] as MpPrtDoorRotating;
			if ( r != null && (MathF.Abs( r.Angle ) > 0.01f || MathF.Abs( r.Goal ) > 0.01f) ) return true;
		}
		return false;
	}
}

/// <summary>Source's entity visibility (CServerNetworkProperty::IsInPVS): an entity is sent to, and so drawn by, a
/// player only when the player's area connects to one of the entity's two areas through open areaportals. Maps rely on
/// it: a huge prop such as a sky dome that passes through closed rooms never shows inside them. The entity's areas are
/// found as the engine finds them (CM_BoxLeafnums over its bounds, at most 128 leaves: the first area, then the last
/// different one). The world itself follows Source's rule for surfaces: a face, displacement or static prop is drawn
/// only when it is in a leaf that the camera's leaf can potentially see (the PVS vvis computed) and whose area is
/// connected. Maps rely on that too: the walls of a closed room float in the open for anyone who looks from outside.
/// Everything comes from the map's own BSP tree, leaf areas, areaportals and visibility.</summary>
public class MpPrtVisibility : Component
{
	[Property] public string DataPath { get; set; } = "";

	const string HiddenTag = "mp_areahidden";
	float[] nx; float[] ny; float[] nz; float[] nd; int[] c0; int[] c1;
	int[] leafArea;
	int[] pKey; int[] pA; int[] pB; Vector3[] pMin; Vector3[] pMax;
	int areaCount;
	bool loaded;
	bool failed;
	MpPrtWorld map;
	List<GameObject> ents = new List<GameObject>();
	List<int> entA1 = new List<int>();
	List<int> entA2 = new List<int>();
	List<bool> entHidden = new List<bool>();
	List<MpPrtAreaPortal> portals = new List<MpPrtAreaPortal>();
	MpPrtAreaPortal[] pEnt;
	// this pass: 0 not looked at yet, 1 open, 2 closed
	int[] pState;
	float nextLook;
	// the world's own pieces, the vis clusters each is in, and vvis's table
	int[] leafCluster; int[] clusterArea; byte[] vis; int clusterCount;
	Dictionary<string, int[]> drawn = new Dictionary<string, int[]>();
	List<GameObject> parts = new List<GameObject>();
	List<int[]> partClusters = new List<int[]>();
	List<bool> partHidden = new List<bool>();
	bool[] reach; bool all = true; bool reachChanged;
	int seenFrom = -2; int seenNext = -2;
	Vector3 lastEye;

	bool Load()
	{
		if ( !FileSystem.Mounted.FileExists( DataPath ) ) { Log.Warning( "MapPorter: visibility file not found: " + DataPath ); return false; }
		string[] lines = FileSystem.Mounted.ReadAllText( DataPath ).Split( '\n' );
		int li = 1;
		int n = int.Parse( lines[li++].Split( ' ' )[1] );
		nx = new float[n]; ny = new float[n]; nz = new float[n]; nd = new float[n]; c0 = new int[n]; c1 = new int[n];
		for ( int i = 0; i < n; i++ )
		{
			string[] t = lines[li++].Split( ' ' );
			nx[i] = float.Parse( t[0], System.Globalization.CultureInfo.InvariantCulture );
			ny[i] = float.Parse( t[1], System.Globalization.CultureInfo.InvariantCulture );
			nz[i] = float.Parse( t[2], System.Globalization.CultureInfo.InvariantCulture );
			nd[i] = float.Parse( t[3], System.Globalization.CultureInfo.InvariantCulture );
			c0[i] = int.Parse( t[4] ); c1[i] = int.Parse( t[5] );
		}
		int m = int.Parse( lines[li++].Split( ' ' )[1] );
		leafArea = new int[m];
		int k = 0;
		while ( k < m )
		{
			string[] t = lines[li++].Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			for ( int j = 0; j < t.Length && k < m; j++ ) { leafArea[k] = int.Parse( t[j] ); if ( leafArea[k] + 1 > areaCount ) areaCount = leafArea[k] + 1; k++; }
		}
		int p = int.Parse( lines[li++].Split( ' ' )[1] );
		pKey = new int[p]; pA = new int[p]; pB = new int[p]; pMin = new Vector3[p]; pMax = new Vector3[p];
		for ( int i = 0; i < p; i++ )
		{
			string[] t = lines[li++].Split( ' ' );
			pKey[i] = int.Parse( t[0] ); pA[i] = int.Parse( t[1] ); pB[i] = int.Parse( t[2] );
			if ( pA[i] + 1 > areaCount ) areaCount = pA[i] + 1;
			if ( pB[i] + 1 > areaCount ) areaCount = pB[i] + 1;
			pMin[i] = new Vector3( F( t[3] ), F( t[4] ), F( t[5] ) );
			pMax[i] = new Vector3( F( t[6] ), F( t[7] ), F( t[8] ) );
		}
		// maps converted before v145 end here
		if ( li >= lines.Length || !lines[li].StartsWith( "clusters " ) ) return true;
		clusterCount = int.Parse( lines[li++].Split( ' ' )[1] );
		leafCluster = new int[m]; clusterArea = new int[clusterCount];
		k = 0;
		while ( k < m )
		{
			string[] t = lines[li++].Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			for ( int j = 0; j < t.Length && k < m; j++ )
			{
				leafCluster[k] = int.Parse( t[j] );
				if ( leafCluster[k] >= 0 && leafCluster[k] < clusterCount ) clusterArea[leafCluster[k]] = leafArea[k];
				k++;
			}
		}
		vis = Convert.FromBase64String( lines[li++].Trim() );
		int d = int.Parse( lines[li++].Split( ' ' )[1] );
		for ( int i = 0; i < d; i++ )
		{
			string[] t = lines[li++].Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			int[] list = new int[t.Length - 1];
			for ( int j = 1; j < t.Length; j++ ) list[j - 1] = int.Parse( t[j] );
			drawn[t[0]] = list;
		}
		return true;
	}

	static float F( string s ) { return float.Parse( s, System.Globalization.CultureInfo.InvariantCulture ); }

	int LeafAt( Vector3 v )
	{
		int node = 0;
		while ( node >= 0 ) node = nx[node] * v.x + ny[node] * v.y + nz[node] * v.z - nd[node] >= 0 ? c0[node] : c1[node];
		return -1 - node;
	}

	// CM_BoxLeafnums_r: front child first where the box straddles a plane
	void BoxLeaves( int node, Vector3 mins, Vector3 maxs, List<int> outLeaves )
	{
		while ( true )
		{
			if ( outLeaves.Count >= 128 ) return;
			if ( node < 0 ) { outLeaves.Add( -1 - node ); return; }
			float a = nx[node], b = ny[node], c = nz[node];
			float dmin = a * (a > 0 ? mins.x : maxs.x) + b * (b > 0 ? mins.y : maxs.y) + c * (c > 0 ? mins.z : maxs.z) - nd[node];
			float dmax = a * (a > 0 ? maxs.x : mins.x) + b * (b > 0 ? maxs.y : mins.y) + c * (c > 0 ? maxs.z : mins.z) - nd[node];
			if ( dmin >= 0 ) node = c0[node];
			else if ( dmax < 0 ) node = c1[node];
			else { BoxLeaves( c0[node], mins, maxs, outLeaves ); node = c1[node]; }
		}
	}

	void Setup()
	{
		loaded = true;
		if ( !Load() ) { failed = true; return; }
		GameObject root = null;
		// next to this object: a gamemode loads the map under an object of its own
		if ( GameObject.Parent != null ) foreach ( GameObject g in GameObject.Parent.Children ) if ( g.Name == "Entities" ) { root = g; break; }
		if ( root == null ) foreach ( GameObject g in Scene.Children ) if ( g.Name == "Entities" ) { root = g; break; }
		if ( root == null ) { failed = true; return; }
		foreach ( MpPrtAreaPortal ap in Scene.GetAllComponents<MpPrtAreaPortal>() ) portals.Add( ap );
		pEnt = new MpPrtAreaPortal[pKey.Length];
		pState = new int[pKey.Length];
		for ( int i = 0; i < pKey.Length; i++ )
			for ( int j = 0; j < portals.Count; j++ ) if ( portals[j].PortalKey == pKey[i] ) { pEnt[i] = portals[j]; break; }
		foreach ( MpPrtFadeBrush f in Scene.GetAllComponents<MpPrtFadeBrush>() )
			for ( int j = 0; j < portals.Count; j++ )
				if ( portals[j].Window != "" && portals[j].Window.ToLower() == f.TargetName.ToLower() ) portals[j].StandIn = f;
		List<int> leaves = new List<int>();
		foreach ( GameObject g in root.Children )
		{
			if ( g.GetComponent<MpPrtAreaPortal>() != null ) continue;
			BBox bb = g.GetBounds();
			if ( bb.Size.Length < 0.01f ) continue;
			leaves.Clear();
			BoxLeaves( 0, bb.Mins, bb.Maxs, leaves );
			int a1 = 0, a2 = 0;
			for ( int i = 0; i < leaves.Count; i++ )
			{
				int ar = leafArea[leaves[i]];
				if ( ar == 0 ) continue;
				if ( a1 != 0 && a1 != ar ) a2 = ar; else a1 = ar;
			}
			if ( a1 == 0 ) continue;
			ents.Add( g ); entA1.Add( a1 ); entA2.Add( a2 ); entHidden.Add( false );
		}
		if ( clusterCount > 0 )
			foreach ( GameObject r in root.Parent != null ? root.Parent.Children : Scene.Children )
			{
				if ( r.Name != "World Faces" && r.Name != "Displacements" && r.Name != "Static Props" ) continue;
				foreach ( GameObject g in r.Children )
				{
					int[] list;
					if ( !drawn.TryGetValue( g.Name, out list ) || list.Length == 0 ) continue;
					parts.Add( g ); partClusters.Add( list ); partHidden.Add( false );
				}
			}
		Log.Info( "MapPorter: visibility of " + ents.Count + " entities follows " + portals.Count + " areaportals, " + parts.Count + " parts of the world follow the map's visibility" );
	}

	bool PortalOpen( Vector3 eye, int index )
	{
		MpPrtAreaPortal ap = pEnt[index];
		// a portal no entity controls stays open
		if ( ap == null ) return true;
		if ( ap.FadeDist > 0 )
		{
			if ( ap.StandIn != null && ap.StandIn.IsValid ) return ap.StandIn.Distance( eye ) < ap.FadeDist;
			Vector3 q = new Vector3( Math.Clamp( eye.x, pMin[index].x, pMax[index].x ), Math.Clamp( eye.y, pMin[index].y, pMax[index].y ), Math.Clamp( eye.z, pMin[index].z, pMax[index].z ) );
			return eye.Distance( q ) < ap.FadeDist;
		}
		return ap.IsOpen();
	}

	int ClusterAt( Vector3 v )
	{
		int c = leafCluster[LeafAt( v )];
		return c < clusterCount ? c : -1;
	}

	// vvis's row for a cluster (runs of zero bytes are packed), added to what is already seen
	void AddSeen( int cluster, byte[] seen )
	{
		int at = vis[4 + cluster * 8] | vis[5 + cluster * 8] << 8 | vis[6 + cluster * 8] << 16 | vis[7 + cluster * 8] << 24;
		int o = 0;
		while ( o < seen.Length && at < vis.Length )
		{
			byte v = vis[at++];
			if ( v == 0 ) { if ( at >= vis.Length ) return; o += vis[at++]; }
			else { seen[o] |= v; o++; }
		}
	}

	void LookAtWorld( Vector3 eye )
	{
		// what comes into view in the next frames is drawn from now on, as the camera can still move after this
		Vector3 ahead = eye + (eye - lastEye).ClampLength( 64 ) * 2;
		lastEye = eye;
		int here = ClusterAt( eye ), next = ClusterAt( ahead );
		if ( here == seenFrom && next == seenNext && !reachChanged ) return;
		seenFrom = here; seenNext = next; reachChanged = false;
		// outside the map the engine draws everything
		bool everything = here < 0;
		byte[] seen = null;
		if ( !everything )
		{
			seen = new byte[(clusterCount + 7) / 8];
			AddSeen( here, seen );
			if ( next >= 0 && next != here ) AddSeen( next, seen );
		}
		for ( int i = 0; i < parts.Count; i++ )
		{
			bool hide = !everything;
			if ( hide )
			{
				int[] list = partClusters[i];
				for ( int j = 0; j < list.Length; j++ )
				{
					int c = list[j];
					if ( (seen[c >> 3] >> (c & 7) & 1) == 0 || (!all && !reach[clusterArea[c]]) ) continue;
					hide = false;
					break;
				}
			}
			if ( hide == partHidden[i] || !parts[i].IsValid ) continue;
			partHidden[i] = hide;
			parts[i].Tags.Set( HiddenTag, hide );
		}
	}

	protected override void OnPreRender()
	{
		if ( Scene.IsEditor ) return;
		if ( !loaded ) Setup();
		if ( failed ) return;
		CameraComponent cam = Scene.Camera;
		if ( cam == null ) return;
		if ( !cam.RenderExcludeTags.Has( HiddenTag ) ) cam.RenderExcludeTags.Add( HiddenTag );
		Vector3 eye = cam.WorldPosition;
		if ( map == null ) map = MpPrtWorld.Of( Scene );
		if ( Time.Now >= nextLook || map.PortalsChanged || (clusterCount > 0 && ClusterAt( eye ) != seenFrom) )
		{
			nextLook = Time.Now + 0.1f;
			map.PortalsChanged = false;
			LookAtEntities( eye );
		}
		if ( clusterCount > 0 ) LookAtWorld( eye );
	}

	void LookAtEntities( Vector3 eye )
	{
		int start = leafArea[LeafAt( eye )];
		bool[] was = reach;
		bool wasAll = all;
		reach = new bool[areaCount];
		all = start == 0;
		if ( !all )
		{
			// flood through open areaportals, as the engine's area flood numbers do
			reach[start] = true;
			for ( int i = 0; i < pState.Length; i++ ) pState[i] = 0;
			bool grew = true;
			while ( grew )
			{
				grew = false;
				for ( int i = 0; i < pKey.Length; i++ )
				{
					if ( reach[pA[i]] == reach[pB[i]] ) continue;
					if ( pState[i] == 0 ) pState[i] = PortalOpen( eye, i ) ? 1 : 2;
					if ( pState[i] == 2 ) continue;
					reach[pA[i]] = true; reach[pB[i]] = true; grew = true;
				}
			}
		}
		if ( was == null || wasAll != all ) reachChanged = true;
		else for ( int i = 0; i < areaCount; i++ ) if ( was[i] != reach[i] ) { reachChanged = true; break; }
		for ( int i = 0; i < ents.Count; i++ )
		{
			GameObject g = ents[i];
			if ( !g.IsValid ) continue;
			bool hide = !all && !reach[entA1[i]] && (entA2[i] == 0 || !reach[entA2[i]]);
			if ( hide == entHidden[i] ) continue;
			entHidden[i] = hide;
			g.Tags.Set( HiddenTag, hide );
		}
	}
}

/// <summary>A prop with a fade distance ("fademaxdist"): not drawn from further away than that. A map maker hides a prop
/// altogether by giving it a distance of 1.</summary>
public class MpPrtFadeDistance : Component
{
	[Property] public float Distance { get; set; } = 1024;

	const string HiddenTag = "mp_farhidden";
	bool hidden;
	float nextLook;

	protected override void OnPreRender()
	{
		if ( Scene.IsEditor || Time.Now < nextLook ) return;
		CameraComponent cam = Scene.Camera;
		if ( cam == null ) return;
		if ( !cam.RenderExcludeTags.Has( HiddenTag ) ) cam.RenderExcludeTags.Add( HiddenTag );
		nextLook = Time.Now + 0.05f;
		bool hide = cam.WorldPosition.Distance( WorldPosition ) > Distance;
		if ( hide == hidden ) return;
		hidden = hide;
		GameObject.Tags.Set( HiddenTag, hide );
	}
}

/// <summary>prop_vehicle_prisoner_pod: holds a player in place, in the pose GMod gives them there, until they press Use.
/// The pose is GMod's own, as the places of a player's joints; it is put on whatever skeleton the player has here.</summary>
public class MpPrtPod : MpPrtEntity, Component.IPressable
{
	/// <summary>Where the passenger's feet go, from the pod.</summary>
	[Property] public Vector3 Seat { get; set; }
	/// <summary>Which way they face, in the world while the pod stands as the map has it.</summary>
	[Property] public float SeatYaw { get; set; }
	[Property] public string Pose { get; set; } = "";
	[Property] public bool Locked { get; set; }
	[Property] public bool StartDisabled { get; set; }
	/// <summary>Whether players can touch it, and so get in with the Use key.</summary>
	[Property] public bool Usable { get; set; }
	[Property, TextArea] public string PlayerOn { get; set; } = "";
	[Property, TextArea] public string PlayerOff { get; set; } = "";

	// the passenger, when it is this machine's own player
	PlayerController rider;
	Vector3 cameFrom;
	float since;
	bool hadInput, hadPressing, hadMotion;
	float builtYaw;
	bool built;

	// everyone in the pose: the rider, and others' players who stand exactly on the seat
	List<PlayerController> posed = new List<PlayerController>();
	List<SkinnedModelRenderer> bodies = new List<SkinnedModelRenderer>();
	// the pose on one model's skeleton
	Model poseModel;
	List<BoneCollection.Bone> bones = new List<BoneCollection.Bone>();
	Transform[] places;

	protected override bool Busy() { return true; }

	Transform SeatPlace()
	{
		if ( !built ) { built = true; builtYaw = WorldRotation.Yaw(); }
		return new Transform( WorldTransform.PointToWorld( Seat ), Rotation.FromYaw( SeatYaw + WorldRotation.Yaw() - builtYaw ) );
	}

	protected override void Tick()
	{
		if ( !built )
		{
			SeatPlace();
			if ( StartDisabled ) foreach ( ModelRenderer r in GameObject.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelf ) ) r.Enabled = false;
		}
		Vector3 at = SeatPlace().Position;
		for ( int i = 0; i < World.Players.Count; i++ )
		{
			PlayerController p = World.Players[i];
			bool here = p == rider || (p.IsProxy && p.WorldPosition.Distance( at ) < 2);
			int have = posed.IndexOf( p );
			if ( here && have < 0 && p.Renderer != null ) { posed.Add( p ); bodies.Add( p.Renderer ); }
			else if ( !here && have >= 0 ) Unpose( have );
		}
		for ( int i = posed.Count - 1; i >= 0; i-- ) if ( !posed[i].IsValid || !bodies[i].IsValid ) Unpose( i );
	}

	void Unpose( int i )
	{
		SkinnedModelRenderer body = bodies[i];
		posed.RemoveAt( i );
		bodies.RemoveAt( i );
		if ( body.IsValid && body.SceneModel != null ) body.SceneModel.ClearBoneOverrides();
	}

	public override void HandleInput( string input, string param, GameObject activator )
	{
		string i = input.ToLower();
		if ( i == "entervehicle" || i == "entervehicleimmediate" ) Enter( activator );
		else if ( i == "exitvehicle" ) Leave();
		else if ( i == "lock" ) Locked = true;
		else if ( i == "unlock" ) Locked = false;
	}

	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e )
	{
		if ( !Usable || Locked || posed.Count > 0 ) return null;
		return new IPressable.Tooltip( "Get in", "event_seat", null );
	}

	bool IPressable.CanPress( IPressable.Event e ) { return Usable && !Locked && posed.Count == 0; }

	bool IPressable.Press( IPressable.Event e )
	{
		if ( !Usable || Locked || e.Source == null ) return false;
		Enter( e.Source.GameObject );
		return rider != null;
	}

	void Enter( GameObject who )
	{
		if ( who == null || rider != null || posed.Count > 0 ) return;
		PlayerController p = who.GetComponent<PlayerController>();
		if ( p == null || p.IsProxy ) return;
		rider = p;
		since = Time.Now;
		cameFrom = p.WorldPosition;
		hadInput = p.UseInputControls;
		hadPressing = p.EnablePressing;
		p.EnablePressing = false;
		if ( p.Body != null ) { hadMotion = p.Body.MotionEnabled; p.Body.MotionEnabled = false; }
		Transform seat = SeatPlace();
		MoveTo( who, seat.Position, true, seat.Rotation.Yaw() );
		Hold();
		Wake();
		Fire( PlayerOn, who );
	}

	void Hold()
	{
		rider.UseInputControls = false;
		rider.WishVelocity = Vector3.Zero;
		rider.WorldPosition = SeatPlace().Position;
	}

	void Leave()
	{
		if ( rider == null ) return;
		GameObject who = rider.IsValid ? rider.GameObject : null;
		LetGo();
		if ( who == null ) return;
		MoveTo( who, cameFrom, false, 0 );
		Fire( PlayerOff, who );
	}

	void LetGo()
	{
		PlayerController p = rider;
		rider = null;
		if ( !p.IsValid ) return;
		p.UseInputControls = hadInput;
		p.EnablePressing = hadPressing;
		if ( p.Body != null ) p.Body.MotionEnabled = hadMotion;
	}

	protected override void OnUpdate()
	{
		if ( Scene.IsEditor || rider == null ) return;
		// gone, or put somewhere else (they died, or a teleport took them)
		if ( !rider.IsValid || rider.WorldPosition.Distance( SeatPlace().Position ) > 100 )
		{
			GameObject who = rider.IsValid ? rider.GameObject : null;
			LetGo();
			Fire( PlayerOff, who );
			return;
		}
		Hold();
		if ( Time.Now - since > 0.5f && Input.Pressed( rider.UseButton ) ) Leave();
	}

	protected override void OnDisabled()
	{
		if ( rider != null ) LetGo();
		for ( int i = posed.Count - 1; i >= 0; i-- ) Unpose( i );
		base.OnDisabled();
	}

	protected override void OnPreRender()
	{
		if ( Pose == "" ) return;
		for ( int i = 0; i < bodies.Count; i++ )
		{
			SkinnedModelRenderer body = bodies[i];
			if ( !body.IsValid || body.Model == null ) continue;
			if ( body.Model != poseModel ) MakePose( body.Model );
			if ( places == null ) continue;
			// from the seat, whichever way the body itself has turned
			Transform seat = SeatPlace();
			Transform own = body.WorldTransform;
			for ( int b = 0; b < bones.Count; b++ ) body.SetBoneTransform( bones[b], own.ToLocal( seat.ToWorld( places[b] ) ) );
		}
	}

	// joints in Pose's order, by the names s&box's human skeletons give them, and the joint each points to
	static string[] JointNames()
	{
		return new string[] { "pelvis", "neck_0", "head",
			"clavicle_l", "arm_upper_l", "arm_lower_l", "hand_l", "leg_upper_l", "leg_lower_l", "ankle_l", "ball_l",
			"clavicle_r", "arm_upper_r", "arm_lower_r", "hand_r", "leg_upper_r", "leg_lower_r", "ankle_r", "ball_r" };
	}

	/// <summary>Turns each limb of the model's own skeleton to point the way GMod's points, so that it keeps its proportions.</summary>
	void MakePose( Model model )
	{
		poseModel = model;
		places = null;
		bones.Clear();
		string[] numbers = Pose.Split( ' ' );
		string[] names = JointNames();
		if ( numbers.Length != names.Length * 3 ) return;
		Vector3[] want = new Vector3[names.Length];
		for ( int j = 0; j < names.Length; j++ ) want[j] = new Vector3( ParseFloat( numbers[j * 3] ), ParseFloat( numbers[j * 3 + 1] ), ParseFloat( numbers[j * 3 + 2] ) );
		int[] boneOf = new int[names.Length];
		for ( int j = 0; j < names.Length; j++ ) boneOf[j] = -1;
		foreach ( BoneCollection.Bone b in model.Bones.AllBones )
		{
			string n = b.Name.ToLower();
			for ( int j = 0; j < names.Length; j++ ) if ( n == names[j] ) boneOf[j] = bones.Count;
			bones.Add( b );
		}
		// a skeleton that isn't a person's stays as it is
		for ( int j = 0; j < names.Length; j++ ) if ( boneOf[j] < 0 ) return;
		Transform[] rest = new Transform[bones.Count];
		int[] jointOf = new int[bones.Count];
		for ( int b = 0; b < bones.Count; b++ ) { rest[b] = bones[b].LocalTransform; jointOf[b] = -1; }
		for ( int j = 0; j < names.Length; j++ ) jointOf[boneOf[j]] = j;
		Transform[] made = new Transform[bones.Count];
		for ( int b = 0; b < bones.Count; b++ )
		{
			int parent = -1;
			if ( bones[b].Parent != null ) parent = bones[b].Parent.Index;
			made[b] = parent >= 0 && parent < b ? made[parent].ToWorld( rest[parent].ToLocal( rest[b] ) ) : rest[b];
			int j = jointOf[b];
			if ( j < 0 ) continue;
			if ( j == 0 )
			{
				Rotation from = Trunk( rest[boneOf[0]].Position, rest[boneOf[1]].Position, rest[boneOf[7]].Position, rest[boneOf[15]].Position );
				Rotation to = Trunk( want[0], want[1], want[7], want[15] );
				made[b].Position = want[0];
				made[b].Rotation = to * from.Inverse * made[b].Rotation;
				continue;
			}
			// the last joint of a limb, and the head, follow the one before
			if ( j == 2 || j == 6 || j == 10 || j == 14 || j == 18 ) continue;
			Vector3 now = made[b].Rotation * (rest[b].Rotation.Inverse * (rest[boneOf[j + 1]].Position - rest[b].Position));
			made[b].Rotation = Rotation.FromToRotation( now.Normal, (want[j + 1] - want[j]).Normal ) * made[b].Rotation;
		}
		// standing, the feet go on the floor whatever the length of the legs
		if ( want[0].z - (want[9].z + want[17].z) * 0.5f > 25 )
		{
			float lift = (want[9].z + want[17].z - made[boneOf[9]].Position.z - made[boneOf[17]].Position.z) * 0.5f;
			for ( int b = 0; b < bones.Count; b++ ) made[b].Position = made[b].Position + Vector3.Up * lift;
		}
		places = made;
	}

	// which way a body's trunk is turned, from its hips and neck
	static Rotation Trunk( Vector3 pelvis, Vector3 neck, Vector3 left, Vector3 right )
	{
		Vector3 up = (neck - pelvis).Normal;
		return Rotation.LookAt( Vector3.Cross( left - right, up ).Normal, up );
	}
}
