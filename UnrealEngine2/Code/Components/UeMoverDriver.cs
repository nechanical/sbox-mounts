namespace UnrealEngine2;

public sealed partial class UeMover
{
	Dictionary<string, SoundEvent> _soundEvents;

	int _currentKey;
	int _targetKey;
	Vector3 _startOffset;
	Angles _startAngles;
	float _progress;
	float _activeMoveDuration;
	bool _moving;
	int _loopDirection = 1;
	float _returnAt = float.PositiveInfinity;
	SoundHandle _activeSound;

	int KeyCount => KeyPositions == null || KeyPositions.Count == 0
		? 0
		: Math.Clamp( Math.Max( NumKeys > 0 ? NumKeys : KeyPositions.Count, InitialKey + 1 ), 0, KeyPositions.Count );
	int HomeKey => KeyPositions == null || KeyPositions.Count == 0 ? 0 : Math.Clamp( InitialKey, 0, KeyPositions.Count - 1 );
	bool IsConstantLoop => string.Equals( InitialState, "ConstantLoop", StringComparison.OrdinalIgnoreCase );
	bool IsToggleState => string.Equals( InitialState, "TriggerToggle", StringComparison.OrdinalIgnoreCase )
		|| string.Equals( InitialState, "Elevator", StringComparison.OrdinalIgnoreCase );

	protected override void OnStart()
	{
		if ( !AutoDrive ) return;
		_currentKey = HomeKey;
		_targetKey = _currentKey;
		_moving = false;
		_loopDirection = 1;
		_returnAt = float.PositiveInfinity;
		ApplyKeyPose( _currentKey );
		if ( IsConstantLoop && KeyCount > 1 )
			MoveToKey( (_currentKey + 1) % KeyCount );
	}

	protected override void OnDisabled() => StopActiveSound();
	protected override void OnDestroy() => StopActiveSound();

	public void RestoreInitialState()
	{
		StopActiveSound();
		_moving = false;
		_loopDirection = 1;
		_returnAt = float.PositiveInfinity;
		_currentKey = HomeKey;
		_targetKey = _currentKey;
		ApplyKeyPose( _currentKey );
		if ( AutoDrive && IsConstantLoop && KeyCount > 1 )
			MoveToKey( (_currentKey + 1) % KeyCount );
	}

	public void GoToFloor( int floorKey )
	{
		if ( KeyPositions == null || KeyPositions.Count == 0 ) return;
		floorKey = Math.Clamp( floorKey, 0, KeyPositions.Count - 1 );
		if ( !_moving && _currentKey == floorKey ) return;

		float duration = MoveTime;
		if ( ElevatorMoveSpeed > 1e-4f )
		{
			var targetPos = BasePosition + KeyPositions[floorKey];
			float dist = (targetPos - LocalPosition).Length;
			duration = MathF.Max( dist / (ElevatorMoveSpeed * UnrealMath.UnitScale), 0.1f );
		}
		MoveToKey( floorKey, duration );
	}

	public void Trigger()
	{
		int count = KeyCount;
		if ( count <= 1 ) return;

		int home = HomeKey;
		int next;
		if ( _moving )
		{
			next = _targetKey == home ? OpenKey( home, count ) : home;
		}
		else if ( _currentKey == home )
		{
			next = OpenKey( home, count );
		}
		else if ( count > 2 && !IsDoor )
		{
			next = (_currentKey + 1) % count;
		}
		else
		{
			next = home;
		}

		if ( ElevatorMoveSpeed > 1e-4f && string.Equals( InitialState, "Elevator", StringComparison.OrdinalIgnoreCase ) )
			GoToFloor( next );
		else
			MoveToKey( next );
	}

	public void MoveToKey( int targetKey ) => MoveToKey( targetKey, MoveTime );

	void MoveToKey( int targetKey, float duration )
	{
		if ( KeyPositions == null || KeyPositions.Count == 0 ) return;
		targetKey = Math.Clamp( targetKey, 0, KeyPositions.Count - 1 );
		if ( !_moving && _currentKey == targetKey ) return;

		// Retail InterpolateTo clamps each leg to 5 ms. Instant loop legs would
		// otherwise start the next leg synchronously from Arrive.
		if ( AutoDrive && IsConstantLoop )
			duration = MathF.Max( duration, 0.005f );

		_startOffset = LocalPosition - BasePosition;
		_startAngles = _moving
			? CurrentInterpolatedAngles()
			: KeyAnglesAt( _currentKey );
		_targetKey = targetKey;
		_progress = 0f;
		_activeMoveDuration = duration;
		_moving = true;
		_returnAt = float.PositiveInfinity;

		StopActiveSound();
		bool opening = targetKey != HomeKey;
		_activeSound = PlayMoverSound( opening ? OpeningSound : ClosingSound );

		if ( duration <= 1e-4f )
			Arrive();
	}

	protected override void OnFixedUpdate()
	{
		if ( !AutoDrive || KeyPositions == null || KeyPositions.Count <= 1 ) return;

		if ( !_moving )
		{
			if ( float.IsFinite( _returnAt ) && Time.Now >= _returnAt )
			{
				_returnAt = float.PositiveInfinity;
				MoveToKey( HomeKey );
			}
			return;
		}

		float duration = MathF.Max( 1e-4f, _activeMoveDuration > 0f ? _activeMoveDuration : MoveTime );
		_progress = MathF.Min( 1f, _progress + Time.Delta / duration );
		float s = SmoothStep( _progress );

		var targetOffset = KeyPositions[_targetKey];
		var targetAngles = KeyAnglesAt( _targetKey );
		LocalPosition = BasePosition + Vector3.Lerp( _startOffset, targetOffset, s );
		LocalRotation = (BaseAngles + InterpolateAngles( _startAngles, targetAngles, s )).ToRotation();

		if ( _activeSound.IsValid() )
			_activeSound.Position = WorldPosition;

		if ( _progress >= 1f )
			Arrive();
	}

	void Arrive()
	{
		_moving = false;
		_currentKey = _targetKey;
		ApplyKeyPose( _currentKey );
		StopActiveSound();

		int count = KeyCount;
		if ( AutoDrive && IsConstantLoop && count > 1 )
		{
			int next;
			if ( OscillatingLoop )
			{
				if ( _currentKey <= 0 ) _loopDirection = 1;
				else if ( _currentKey >= count - 1 ) _loopDirection = -1;
				next = Math.Clamp( _currentKey + _loopDirection, 0, count - 1 );
			}
			else
			{
				next = (_currentKey + 1) % count;
			}
			if ( next != _currentKey )
				MoveToKey( next );
			return;
		}

		bool atHome = _currentKey == HomeKey;
		PlayMoverSound( atHome ? ClosedSound : OpenedSound );

		if ( !IsToggleState && !atHome && StayOpenTime > 0f )
			_returnAt = Time.Now + StayOpenTime;
	}

	void ApplyKeyPose( int key )
	{
		if ( KeyPositions == null || key < 0 || key >= KeyPositions.Count ) return;
		LocalPosition = BasePosition + KeyPositions[key];
		LocalRotation = (BaseAngles + KeyAnglesAt( key )).ToRotation();
	}

	Angles KeyAnglesAt( int key )
		=> KeyRotations != null && key >= 0 && key < KeyRotations.Count ? KeyRotations[key] : default;

	internal Angles InterpolateAngles( Angles from, Angles to, float t )
		=> UseShortestRotation
			? Angles.Lerp( from, to, t )
			: new Angles(
				from.pitch + (to.pitch - from.pitch) * t,
				from.yaw + (to.yaw - from.yaw) * t,
				from.roll + (to.roll - from.roll) * t );

	Angles CurrentInterpolatedAngles()
		=> InterpolateAngles( _startAngles, KeyAnglesAt( _targetKey ), SmoothStep( _progress ) );

	static int OpenKey( int home, int count ) => home == 0 ? 1 : (home + 1) % count;
	static float SmoothStep( float t ) => t * t * (3f - 2f * t);

	SoundHandle PlayMoverSound( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) || !path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			return null;

		_soundEvents ??= new Dictionary<string, SoundEvent>( 4, StringComparer.OrdinalIgnoreCase );
		if ( !_soundEvents.TryGetValue( path, out var evt ) )
		{
			var file = SoundFile.Load( path );
			evt = file != null && !file.IsError
				? new SoundEvent { Sounds = [file], DistanceAttenuation = true, Distance = 1024f }
				: null;
			_soundEvents[path] = evt;
		}
		return evt != null ? Sound.Play( evt, WorldPosition ) : null;
	}

	void StopActiveSound()
	{
		if ( _activeSound.IsValid() ) _activeSound.Stop();
		_activeSound = null;
	}

	bool Component.IPressable.CanPress( Component.IPressable.Event e )
		=> AutoDrive && !StartSealed && KeyCount > 1;

	bool Component.IPressable.Press( Component.IPressable.Event e )
	{
		if ( !AutoDrive || StartSealed || KeyCount <= 1 ) return false;
		Trigger();
		return true;
	}
}
