using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Oblivion.Formats.World;

namespace Sandbox.Mounting.Oblivion;

/// <summary>
/// A character's weapon: the best one it carries (Equipment.Outfit, as the game equips it), shown sheathed (BackWeapon for
/// two-handers, staves and bows, else SideWeapon: MiddleHighProcess::GetSheathedWeaponBone) and in hand (the "Weapon" node)
/// while it fights, attacking at the weapon's speed (Actor: SetAttackSpeed(weapon fSpeed)) with its damage and reach.
/// Bows and staves aren't used yet (ranged combat): a character carrying only those fights with its fists.
/// </summary>
partial class OblivionCreatureNpc
{
	/// <summary>The melee weapon it fights with, or null for its fists.</summary>
	public WeaponRecord Weapon { get; private set; }

	/// <summary>Its default outfit: worn armour and clothing (form IDs) and its best weapon.</summary>
	public (List<uint> Worn, WeaponRecord Weapon) Outfit { get; private set; }

	GameObject _weaponObject;
	OblivionBoneFollower _weaponFollower, _scabbardFollower;

	/// <summary>The weapon formulas on the mounted game's settings (made again when a remount brings new ones).</summary>
	public static WeaponFormulas WeaponRules
	{
		get
		{
			var settings = OblivionActors.Settings;
			if ( _weaponRules is null || !ReferenceEquals( _weaponRulesSettings, settings ) )
			{
				_weaponRules = new WeaponFormulas( settings );
				_weaponRulesSettings = settings;
			}
			return _weaponRules;
		}
	}
	static WeaponFormulas _weaponRules;
	static IReadOnlyDictionary<string, float> _weaponRulesSettings;

	/// <summary>The armour rating of what it wears (Character::GetArmorRating: per piece with its armour skill, capped).</summary>
	public float ArmorRating { get; private set; }

	static bool IsMelee( WeaponRecord weapon ) => weapon is { Type: >= 0 and <= 3 };

	/// <summary>The animation set a character fights with, given its outfit's best weapon: "onehand" (one-handed blades and
	/// blunts), "twohand", or "handtohand" (no melee weapon: bows and staves aren't used yet).</summary>
	public static string WeaponSetFor( WeaponRecord weapon ) => !IsMelee( weapon ) ? "handtohand" : weapon.Type is 1 or 3 ? "twohand" : "onehand";

	/// <summary>The animation set it fights with: "handtohand", "onehand" (one-handed blades and blunts) or "twohand".</summary>
	public string WeaponSet => WeaponSetFor( Weapon );

	/// <summary>Weapon out: while it fights (not fleeing).</summary>
	bool WeaponDrawn => CombatTarget.IsValid() && !Fleeing;

	/// <summary>Whether its weapon (or fists) is where it wants it: not mid-draw or mid-sheathe. Creatures always are.</summary>
	public bool WeaponReady => Stats is not { IsCreature: false } || (_switchAt < 0 && _weaponInHand == _drawWanted && _drawWanted == WeaponDrawn);

	/// <summary>The attack animations' speed: the weapon's (fists and creatures 1).</summary>
	public float AttackSpeed => Weapon is { Speed: > 0 } w ? w.Speed : 1;

	/// <summary>One of the armour pieces it wears (Actor::GetRandomWornArmor), or null.</summary>
	public ArmorRecord RandomWornArmor()
	{
		if ( Outfit.Worn is not { } worn ) return null;
		var pieces = worn.Select( id => OblivionActors.Items.Armor.GetValueOrDefault( id ) ).Where( a => a is { IsClothing: false } ).ToList();
		return pieces.Count == 0 ? null : pieces[_random.Next( pieces.Count )];
	}

	void SetUpEquipment()
	{
		if ( Stats is not { IsCreature: false } || !OblivionActors.Outfits.TryGetValue( Stats.FormId, out var outfit ) ) return;
		Outfit = outfit;
		Weapon = IsMelee( outfit.Weapon ) ? outfit.Weapon : null;
		if ( Stats.Npc is { } npc )
			ArmorRating = WeaponRules.TotalArmorRating( outfit.Worn.Select( id => OblivionActors.Items.Armor.GetValueOrDefault( id ) ).Where( a => a is not null ), npc );
		if ( OblivionLog.DebugEnabled )
			OblivionLog.Debug( $"'{GameObject.Name}' ({Stats.EditorId}) wears {string.Join( ", ", outfit.Worn.Select( id => OblivionActors.Items.Armor.GetValueOrDefault( id )?.EditorId ?? id.ToString( "X8" ) ) )} (armour rating {ArmorRating:0}), wields {outfit.Weapon?.EditorId ?? "nothing"}{(outfit.Weapon is not null && Weapon is null ? " (ranged: fists for now)" : "")}" );
		if ( Weapon?.Model is { Length: > 0 } model ) _ = LoadWeaponModel( model );
	}

	async Task LoadWeaponModel( string model )
	{
		var path = model.Replace( '/', '\\' ).ToLowerInvariant();
		if ( !path.StartsWith( "meshes\\" ) ) path = "meshes\\" + path;
		if ( OblivionMount.Current is not { } mount ) return;
		try
		{
			// decoded on a worker; the weapon and its scabbard ("Scb") built apart, as the game splits them
			var prepared = await mount.RunWorker( _ => CellObjects.PrepareForBrowsing( mount, path ) );
			await GameTask.MainThread();
			if ( !this.IsValid() || prepared is null ) return;
			var (weapon, scabbard) = CellObjects.BuildWeaponModels( mount, prepared );
			if ( weapon is null ) return;
			_weaponObject = Attach( "Weapon", weapon, out _weaponFollower );
			if ( scabbard is not null )
				Attach( "Scabbard", scabbard, out _scabbardFollower );
			UpdateWeaponPlacement();
		}
		catch ( Exception e ) { OblivionLog.Error( $"weapon model {path} for '{GameObject.Name}'", e ); }
	}

	bool _drawWanted, _weaponInHand;
	float _switchAt = -1;
	string _placedOn;

	/// <summary>
	/// Drawing and sheathing: when it starts or stops fighting it plays its set's equip or unequip group, and the weapon
	/// moves between sheath and hand at that group's "Attach" or "Detach" text key, as the game's biped does.
	/// </summary>
	void UpdateEquipment()
	{
		if ( Stats is not { IsCreature: false } ) return;
		bool want = WeaponDrawn;
		if ( want != _drawWanted )
		{
			_drawWanted = want;
			var sequence = PlayAction( WeaponSet + (want ? "equip" : "unequip") );
			// the key's time in the sequence, at the rate the action plays (equip groups play at 1)
			float at = sequence?.KeyTime( want ? "attach" : "detach" ) ?? 0;
			_switchAt = Time.Now + at;
		}
		if ( _switchAt >= 0 && Time.Now >= _switchAt )
		{
			_weaponInHand = _drawWanted;
			_switchAt = -1;
		}
		UpdateWeaponPlacement();
	}

	/// <summary>A drawn-only child that follows one of the body's bones (on its own, so it keeps following the ragdoll).</summary>
	GameObject Attach( string name, Model model, out OblivionBoneFollower follower )
	{
		var go = new GameObject( GameObject, true, name );
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked | GameObjectFlags.Hidden;
		go.AddComponent<ModelRenderer>().Model = model;
		follower = go.AddComponent<OblivionBoneFollower>();
		follower.Body = Renderer;
		follower.Bone = SheathBone;
		return go;
	}

	/// <summary>Where it sheathes its weapon: BackWeapon for two-handers, staves and bows, else SideWeapon.</summary>
	string SheathBone => Weapon?.Type is 1 or 3 or 4 or 5 ? "BackWeapon" : "SideWeapon";

	/// <summary>Moves the weapon to its node: in hand once drawn, sheathed otherwise (the scabbard stays sheathed).</summary>
	void UpdateWeaponPlacement()
	{
		if ( !this.IsValid() || !_weaponFollower.IsValid() || Weapon is null ) return;
		_weaponFollower.Body = Renderer;
		if ( _scabbardFollower.IsValid() ) _scabbardFollower.Body = Renderer;
		string bone = _weaponInHand ? "Weapon" : SheathBone;
		if ( _placedOn != bone )
		{
			_placedOn = bone;
			_weaponFollower.Bone = bone;
			OblivionLog.Debug( $"'{GameObject.Name}' weapon {Weapon.EditorId} on {bone}" );
		}
	}
}
