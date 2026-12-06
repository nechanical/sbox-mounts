namespace UnrealEngine2;

public sealed class UeTriggerLight : UeMapActor
{
	[Property] public string Mode { get; set; }
	[Property] public bool InitiallyOn { get; set; }
	[Property] public float Duration { get; set; }
	[Property] public bool DelayFullOn { get; set; }
	[Property] public Color FullColor { get; set; }
	public bool TargetOn { get; private set; }
	float _alpha;

	protected override void OnStart() => RestoreInitialState();
	public void RestoreInitialState()
	{
		TargetOn = InitiallyOn;
		Apply( TargetOn ? 1 : 0 );
	}
	public void Trigger() => SetTarget( Mode switch
	{
		"triggertoggle" => !TargetOn, "triggercontrol" => !InitiallyOn, "triggerturnson" => true, _ => false
	} );
	public void UnTrigger() { if ( Mode == "triggercontrol" ) SetTarget( InitiallyOn ); }
	public void SetTarget( bool on )
	{
		TargetOn = on;
		if ( Duration <= 0 ) Apply( on ? 1 : 0 );
	}
	protected override void OnUpdate()
	{
		float target = TargetOn ? 1 : 0;
		if ( target != _alpha ) Apply( Duration > 0 ? Math.Clamp( _alpha + (TargetOn ? 1 : -1) * Time.Delta / Duration, 0, 1 ) : target );
	}
	void Apply( float alpha )
	{
		_alpha = alpha;
		if ( GetComponent<Light>( true ) is not { } light ) return;
		float brightness = DelayFullOn ? (alpha == 0 || TargetOn && alpha < 1 ? 0 : 1) : alpha;
		light.LightColor = FullColor * brightness;
		light.Enabled = brightness > 0;
	}
}
