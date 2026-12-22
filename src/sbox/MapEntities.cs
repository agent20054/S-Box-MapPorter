using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

// Runtime behaviour for brush entities converted from Source maps by MapPorter.
// MapMover    = func_door / func_movelinear (slides along a direction)
// MapButton   = func_button (fires outputs like "Elevator1,Open,,1")
// MapPressRelay sits on each brush piece so the player's Use key reaches the entity.

namespace MapPorter;



/// <summary>A named map entity that outputs can target (the Source "targetname").</summary>
public abstract class MapEntity : Component
{
	[Property] public string TargetName { get; set; } = "";

	/// <summary>Handle a Source input such as Open, Close, Toggle, Press.</summary>
	public virtual void Input( string input, string param, GameObject activator ) { }

	/// <summary>Called by MapPressRelay when a player presses Use on one of this entity's pieces.</summary>
	public virtual bool Use( GameObject activator ) => false;
	public virtual bool CanUse => false;

	public static void Fire( Scene scene, string outputs, GameObject activator )
	{
		if ( string.IsNullOrWhiteSpace( outputs ) ) return;
		var parsed = new List<(string Target, string Input, string Param, float Delay)>();
		foreach ( var line in outputs.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var p = line.Split( ',' );
			if ( p.Length < 2 ) continue;
			var delay = p.Length > 3 && float.TryParse( p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d ) ? d : 0f;
			parsed.Add( (p[0].Trim(), p[1].Trim(), p.Length > 2 ? p[2] : "", delay) );
		}
		// "X,Close" and "X,Open" fired together act as a toggle (a common Source elevator trick)
		var toggles = parsed.GroupBy( o => (o.Target.ToLowerInvariant(), o.Delay) )
			.Where( g => g.Any( o => o.Input.Equals( "Open", StringComparison.OrdinalIgnoreCase ) ) && g.Any( o => o.Input.Equals( "Close", StringComparison.OrdinalIgnoreCase ) ) )
			.Select( g => g.Key ).ToHashSet();
		foreach ( var key in toggles )
		{
			parsed.RemoveAll( o => (o.Target.ToLowerInvariant(), o.Delay) == key && (o.Input.Equals( "Open", StringComparison.OrdinalIgnoreCase ) || o.Input.Equals( "Close", StringComparison.OrdinalIgnoreCase )) );
			parsed.Add( (key.Item1, "Toggle", "", key.Delay) );
		}
		foreach ( var o in parsed ) _ = FireLater( scene, o.Target, o.Input, o.Param, o.Delay, activator );
	}

	static async System.Threading.Tasks.Task FireLater( Scene scene, string target, string input, string param, float delay, GameObject activator )
	{
		if ( delay > 0 ) await GameTask.DelaySeconds( delay );
		foreach ( var e in scene.GetAllComponents<MapEntity>().Where( x => string.Equals( x.TargetName, target, StringComparison.OrdinalIgnoreCase ) ).ToList() )
			e.Input( input, param, activator );
	}
}

/// <summary>func_door / func_movelinear: slides between closed (0) and open (1).</summary>
public sealed class MapMover : MapEntity
{
	/// <summary>World direction it opens towards.</summary>
	[Property] public Vector3 MoveDirection { get; set; } = Vector3.Up;
	[Property] public float Distance { get; set; } = 64;
	[Property] public float Speed { get; set; } = 100;
	/// <summary>Seconds before closing again; -1 stays open.</summary>
	[Property] public float Wait { get; set; } = -1;
	[Property] public float StartPosition { get; set; } = 0;
	[Property] public bool UseOpens { get; set; }
	[Property] public bool TouchOpens { get; set; }
	[Property] public bool Toggle { get; set; }
	[Property] public bool Locked { get; set; }
	/// <summary>Half-size of the box players must be in to open it by touch.</summary>
	[Property] public Vector3 TouchExtents { get; set; } = new( 64, 64, 64 );
	[Property, TextArea] public string OnOpen { get; set; } = "";
	[Property, TextArea] public string OnClose { get; set; } = "";
	[Property, TextArea] public string OnFullyOpen { get; set; } = "";
	[Property, TextArea] public string OnFullyClosed { get; set; } = "";

	[Sync] public float Position { get; set; }
	[Sync] public float Goal { get; set; }

	Vector3 closedPos;
	TimeSince sinceArrived;
	bool arrived = true;

	protected override void OnStart()
	{
		closedPos = WorldPosition - MoveDirection.Normal * Distance * StartPosition;
		Position = Goal = StartPosition;
	}

	public override bool CanUse => UseOpens && !Locked;

	public override bool Use( GameObject activator )
	{
		if ( !CanUse ) return false;
		if ( Goal > 0.5f && (Toggle || Wait < 0) ) Close( activator ); else Open( activator );
		return true;
	}

	public void Open( GameObject activator = null )
	{
		if ( Goal == 1 ) return;
		Goal = 1; arrived = false;
		Fire( Scene, OnOpen, activator );
	}

	public void Close( GameObject activator = null )
	{
		if ( Goal == 0 ) return;
		Goal = 0; arrived = false;
		Fire( Scene, OnClose, activator );
	}

	public override void Input( string input, string param, GameObject activator )
	{
		switch ( input.ToLowerInvariant() )
		{
			case "open": Open( activator ); break;
			case "close": Close( activator ); break;
			case "toggle": if ( Goal > 0.5f ) Close( activator ); else Open( activator ); break;
			case "lock": Locked = true; break;
			case "unlock": Locked = false; break;
			case "setposition":
				if ( float.TryParse( param, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p ) ) { Goal = Math.Clamp( p, 0, 1 ); arrived = false; }
				break;
		}
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;

		if ( TouchOpens && !Locked && Goal < 1 && PlayerNear() ) Open();

		if ( Position != Goal )
		{
			var step = Distance > 0 ? Speed * Time.Delta / Distance : 1;
			Position = Position < Goal ? MathF.Min( Goal, Position + step ) : MathF.Max( Goal, Position - step );
		}
		else if ( !arrived )
		{
			arrived = true; sinceArrived = 0;
			Fire( Scene, Goal >= 1 ? OnFullyOpen : OnFullyClosed, null );
		}
		else if ( Goal >= 1 && Wait >= 0 && !Toggle && sinceArrived > Wait && !(TouchOpens && PlayerNear()) )
		{
			Close();
		}

		WorldPosition = closedPos + MoveDirection.Normal * Distance * Position;
	}

	bool PlayerNear()
	{
		var box = new BBox( closedPos - TouchExtents, closedPos + TouchExtents );
		return Scene.GetAllComponents<PlayerController>().Any( p => box.Contains( p.WorldPosition ) );
	}
}

/// <summary>func_button: fires its outputs when used.</summary>
public sealed class MapButton : MapEntity
{
	[Property, TextArea] public string OnPressed { get; set; } = "";
	[Property] public float Wait { get; set; } = 1;
	[Property] public bool UseActivates { get; set; } = true;
	[Property] public bool Locked { get; set; }

	TimeSince sincePressed = 999;

	public override bool CanUse => UseActivates && !Locked && sincePressed > Wait;

	public override bool Use( GameObject activator )
	{
		if ( !CanUse ) return false;
		Press( activator );
		return true;
	}

	[Rpc.Host]
	void Press( GameObject activator )
	{
		if ( sincePressed < Wait ) return;
		sincePressed = 0;
		Fire( Scene, OnPressed, activator );
	}

	public override void Input( string input, string param, GameObject activator )
	{
		switch ( input.ToLowerInvariant() )
		{
			case "press": Press( activator ); break;
			case "lock": Locked = true; break;
			case "unlock": Locked = false; break;
		}
	}
}

/// <summary>Lets the Use key on a brush piece reach the MapEntity on its parent.</summary>
public sealed class MapPressRelay : Component, Component.IPressable
{
	MapEntity Target => GameObject.Parent?.GetComponent<MapEntity>();

	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e ) => Target is { CanUse: true } ? new IPressable.Tooltip( "Use", "touch_app", null ) : null;

	bool IPressable.CanPress( IPressable.Event e ) => Target is { CanUse: true };

	bool IPressable.Press( IPressable.Event e )
	{
		var t = Target;
		return t is not null && t.Use( e.Source?.GameObject );
	}
}

/// <summary>prop_door_rotating: swings around its hinge (the model origin) away from whoever opens it.</summary>
public sealed class MapDoorRotating : MapEntity, Component.IPressable
{
	[Property] public float Distance { get; set; } = 90;
	/// <summary>Degrees per second.</summary>
	[Property] public float Speed { get; set; } = 100;
	/// <summary>Seconds before closing again; -1 stays open.</summary>
	[Property] public float Wait { get; set; } = -1;
	[Property] public bool Locked { get; set; }
	[Property] public bool UseOpens { get; set; } = true;
	/// <summary>0 = either way, 1 = forward only, 2 = backward only (Source "opendir").</summary>
	[Property] public int OpenDirection { get; set; }
	[Property, TextArea] public string OnOpen { get; set; } = "";
	[Property, TextArea] public string OnClose { get; set; } = "";

	[Sync] public float Angle { get; set; }
	[Sync] public float Goal { get; set; }

	Rotation closedRot;
	TimeSince sinceOpened;

	protected override void OnStart() => closedRot = WorldRotation;

	public override bool CanUse => UseOpens && !Locked;

	public override bool Use( GameObject activator )
	{
		if ( !CanUse ) return false;
		if ( Goal != 0 ) Close(); else Open( activator );
		return true;
	}

	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e ) => CanUse ? new IPressable.Tooltip( Goal != 0 ? "Close" : "Open", "door_front", null ) : null;
	bool IPressable.CanPress( IPressable.Event e ) => CanUse;
	bool IPressable.Press( IPressable.Event e ) => Use( e.Source?.GameObject );

	public void Open( GameObject activator = null )
	{
		var sign = 1f;
		if ( OpenDirection == 2 ) sign = -1;
		else if ( OpenDirection == 0 && activator.IsValid() )
		{
			// swing away from the activator
			var toActivator = activator.WorldPosition - WorldPosition;
			sign = Vector3.Dot( toActivator, closedRot.Forward ) > 0 ? -1 : 1;
		}
		Goal = Distance * sign;
		sinceOpened = 0;
		Fire( Scene, OnOpen, activator );
	}

	public void Close()
	{
		if ( Goal == 0 ) return;
		Goal = 0;
		Fire( Scene, OnClose, null );
	}

	public override void Input( string input, string param, GameObject activator )
	{
		switch ( input.ToLowerInvariant() )
		{
			case "open": Open( activator ); break;
			case "close": Close(); break;
			case "toggle": if ( Goal != 0 ) Close(); else Open( activator ); break;
			case "lock": Locked = true; break;
			case "unlock": Locked = false; break;
		}
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;
		if ( Angle != Goal )
		{
			var step = Speed * Time.Delta;
			Angle = Angle < Goal ? MathF.Min( Goal, Angle + step ) : MathF.Max( Goal, Angle - step );
		}
		else if ( Goal != 0 && Wait >= 0 && sinceOpened > Wait + MathF.Abs( Distance ) / MathF.Max( 1, Speed ) ) Close();
		WorldRotation = closedRot * Rotation.FromYaw( Angle );
	}
}
