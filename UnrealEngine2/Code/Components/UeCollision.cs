using Sandbox.Physics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace UnrealEngine2;

public static class UeCollision
{
	public const string SweepOnly = "ue2_block_non_zero_extent";
	public const string LineOnly = "ue2_no_non_zero_extent";
	static readonly string[] DefaultHullExclusions = [LineOnly];
	static readonly ConditionalWeakTable<CollisionRules, ConcurrentDictionary<string, string[]>> HullExclusionsByRules = new();

	/// <summary>Use with a zero-extent world query. Physical blockers for movement can have different geometry.</summary>
	public static SceneTrace ForUnrealLine( this SceneTrace trace ) => trace.WithoutTags( SweepOnly, "ue2_class_blocker" );

	// CharacterController switches between project rules and an explicit exclusion list. Its
	// project-rule trace treats unrelated gameplay tags as additional collision filters.
	// Select a single UE pawn class and use the same exclusions for sweeps and controllers.
	public static string[] HullExclusions( Scene scene, string pawnClass )
	{
		var rules = scene?.PhysicsWorld?.CollisionRules;
		if ( rules == null ) return DefaultHullExclusions;

		// SetRule replaces the rules object, so a changed mask gets a fresh cache.
		var byPawn = HullExclusionsByRules.GetValue( rules, static _ => new( StringComparer.OrdinalIgnoreCase ) );
		return byPawn.GetOrAdd( pawnClass ?? string.Empty, static (pawn, collisionRules) => collisionRules.Defaults.Keys
			.Where( tag => tag.StartsWith( ClassFilterPrefix, StringComparison.Ordinal )
				&& collisionRules.GetCollisionRule( tag, pawn ) == CollisionRules.Result.Ignore )
			.Prepend( LineOnly ).ToArray(), rules );
	}

	public static SceneTrace ForUnrealHull( this SceneTrace trace, Scene scene, string pawnClass )
		=> trace.WithoutTags( HullExclusions( scene, pawnClass ) );

	internal static void SetExtentTags( GameObject owner, bool line, bool sweep )
	{
		if ( !line && sweep ) owner.Tags.Add( SweepOnly );
		if ( line ) owner.Tags.Add( "ue2_block_zero_extent" );
		if ( !sweep )
		{
			owner.Tags.Add( LineOnly, "nonav" );
			owner.GetOrAddComponent<UeLineCollider>();
		}
	}

	const string ClassFilterPrefix = "ue2_bv_";
	static readonly string[] ZedClasses = { "zombieboss", "zombiebloat", "zombieclot", "zombiecrawler", "zombiefleshpound",
		"zombiegorefast", "zombiehusk", "zombiescrake", "zombiesiren", "zombiestalker" };

	internal static string ClassFilterTag( List<string> classes )
	{
		// Long tags are silently dropped by GameObject.Tags. Hash the sorted set so different
		// scenes loaded into the same physics world agree on the same short filter name.
		string key = string.Join( "|", classes.Select( c => c.ToLowerInvariant() ).Distinct().Order( StringComparer.Ordinal ) );
		ulong hash = 14695981039346656037UL;
		foreach ( char c in key ) hash = unchecked( (hash ^ c) * 1099511628211UL );
		return $"{ClassFilterPrefix}{hash:x16}";
	}

	internal static IEnumerable<string> PawnTags( IEnumerable<string> classes )
	{
		var names = classes.Select( c => c.Split( '.' ).Last().ToLowerInvariant() ).ToHashSet();
		bool allZeds = names.Overlaps( new[] { "actor", "pawn", "monster", "kfmonster" } );
		if ( allZeds ) names.UnionWith( ZedClasses );
		foreach ( string name in names ) yield return "ue2_" + name;
		if ( names.Overlaps( new[] { "actor", "pawn", "xpawn", "kfpawn", "kfhumanpawn" } ) ) yield return "player";
		if ( allZeds || ZedClasses.All( names.Contains ) ) yield return "zed";
		if ( names.Overlaps( new[] { "actor", "pickup", "cashpickup" } ) ) yield return "cash";
	}

	internal static void SetRule( Scene scene, string tag, IEnumerable<string> block )
	{
		if ( string.IsNullOrEmpty( tag ) || scene?.PhysicsWorld == null ) return;
		var world = scene.PhysicsWorld;
		var current = world.CollisionRules;
		bool exists = current?.Defaults.GetValueOrDefault( tag ) == CollisionRules.Result.Ignore;
		if ( exists == (block != null) ) return;
		// The project config is shared. Only modify a copy belonging to this physics world.
		var rules = new CollisionRules();
		if ( current != null )
		{
			rules.Defaults = new( current.Defaults );
			rules.Pairs = new( current.Pairs );
		}
		if ( block != null )
		{
			rules.Defaults[tag] = CollisionRules.Result.Ignore;
			foreach ( var other in block ) rules.Pairs[(tag, other)] = CollisionRules.Result.Collide;
		}
		else
		{
			rules.Defaults.Remove( tag );
			foreach ( var pair in rules.Pairs.Keys.Where( p => p.Contains( tag ) ).ToArray() ) rules.Pairs.Remove( pair );
		}
		// Refresh the engine's tokenized pair lookup after changing the public dictionaries.
#pragma warning disable CS0612, CS0618
		rules.Clean();
#pragma warning restore CS0612, CS0618
		world.CollisionRules = rules;
	}
}

// A map change can reuse a physics world. Remove the last reference to a class mask
// so a later map's trace cannot fill its exclusion list with old masks.
public sealed class UeBarrierRules : GameObjectSystem<UeBarrierRules>
{
	readonly Dictionary<string, int> users = new();
	public UeBarrierRules( Scene scene ) : base( scene ) { }

	internal void Add( string tag, IEnumerable<string> block )
	{
		int count = users.GetValueOrDefault( tag );
		users[tag] = count + 1;
		if ( count == 0 ) UeCollision.SetRule( Scene, tag, block );
	}

	internal void Remove( string tag )
	{
		if ( !users.TryGetValue( tag, out var count ) ) return;
		if ( count > 1 ) { users[tag] = count - 1; return; }
		users.Remove( tag );
		UeCollision.SetRule( Scene, tag, null );
	}
}

public sealed class UeLineCollider : Component, Component.ExecuteInEditor
{
	protected override void OnEnabled() => Scene?.GetSystem<UeBarrierRules>()?.Add( UeCollision.LineOnly, Array.Empty<string>() );
	protected override void OnDisabled() => Scene?.GetSystem<UeBarrierRules>()?.Remove( UeCollision.LineOnly );
}

public sealed partial class UeBlockingVolume
{
	protected override void OnEnabled()
	{
		if ( ClassBlocker && !string.IsNullOrEmpty( RuleTag ) ) Scene?.GetSystem<UeBarrierRules>()?.Add( RuleTag, UeCollision.PawnTags( BlockedClasses ) );
	}

	protected override void OnDisabled()
	{
		if ( ClassBlocker && !string.IsNullOrEmpty( RuleTag ) ) Scene?.GetSystem<UeBarrierRules>()?.Remove( RuleTag );
	}

	public void RestoreInitialState()
	{
		if ( IsToggleable && GetComponent<ModelCollider>( true ) is { } collider )
			collider.Enabled = InitiallyColliding && (BlockZeroExtentTraces || BlockNonZeroExtentTraces);
	}

	public void Trigger()
	{
		if ( IsToggleable && GetComponent<ModelCollider>( true ) is { } collider ) collider.Enabled = !collider.Enabled;
	}
}
