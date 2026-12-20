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
	public (System.Collections.Generic.List<uint> Worn, WeaponRecord Weapon) Outfit { get; private set; }

	GameObject _weaponObject;

	public static WeaponFormulas WeaponRules => _weaponRules ??= new WeaponFormulas( OblivionActors.Settings );
	static WeaponFormulas _weaponRules;

	/// <summary>The armour rating of what it wears (Character::GetArmorRating: per piece with its armour skill, capped).</summary>
	public float ArmorRating { get; private set; }

	static bool IsMelee( WeaponRecord weapon ) => weapon is { Type: >= 0 and <= 3 };

	/// <summary>The animation set it fights with: "handtohand", "onehand" (one-handed blades and blunts) or "twohand".</summary>
	public string WeaponSet => Weapon is null ? "handtohand" : Weapon.Type is 1 or 3 ? "twohand" : "onehand";

	/// <summary>Weapon out: while it fights (not fleeing).</summary>
	bool WeaponDrawn => CombatTarget.IsValid() && !Fleeing;

	/// <summary>The attack animations' speed: the weapon's (fists and creatures 1).</summary>
	public float AttackSpeed => Weapon is { Speed: > 0 } w ? w.Speed : 1;

	void SetUpEquipment()
	{
		if ( Stats is not { IsCreature: false } || !OblivionActors.Outfits.TryGetValue( Stats.FormId, out var outfit ) ) return;
		Outfit = outfit;
		Weapon = IsMelee( outfit.Weapon ) ? outfit.Weapon : null;
		if ( Stats.Npc is { } npc )
			ArmorRating = WeaponRules.TotalArmorRating( outfit.Worn.Select( id => OblivionActors.Items.Armor.GetValueOrDefault( id ) ).Where( a => a is not null ), npc );
		Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: '{GameObject.Name}' ({Stats.EditorId}) wears {string.Join( ", ", outfit.Worn.Select( id => OblivionActors.Items.Armor.GetValueOrDefault( id )?.EditorId ?? id.ToString( "X8" ) ) )} (armour rating {ArmorRating:0}), wields {outfit.Weapon?.EditorId ?? "nothing"}{(outfit.Weapon is not null && Weapon is null ? " (ranged: fists for now)" : "")}" );
		if ( Weapon?.Model is { Length: > 0 } model ) _ = LoadWeaponModel( model );
	}

	async Task LoadWeaponModel( string model )
	{
		var path = model.Replace( '\\', '/' ).ToLowerInvariant();
		if ( !path.StartsWith( "meshes/" ) ) path = "meshes/" + path;
		if ( path.EndsWith( ".nif" ) ) path = path[..^4];
		try
		{
			var loaded = await Model.LoadAsync( $"mount://oblivion/{path}.vmdl" );
			if ( !this.IsValid() || loaded is not { IsError: false } ) return;
			_weaponObject = new GameObject( GameObject, true, "Weapon" );
			_weaponObject.AddComponent<ModelRenderer>().Model = loaded;
			UpdateWeaponPlacement();
		}
		catch ( Exception e ) { Sandbox.Internal.GlobalGameNamespace.Log.Info( $"Oblivion: weapon model {path} for '{GameObject.Name}': {e.Message}" ); }
	}

	/// <summary>Keeps the weapon on its node: in hand while fighting, sheathed otherwise.</summary>
	void UpdateWeaponPlacement()
	{
		if ( !_weaponObject.IsValid() || !Renderer.IsValid() || Weapon is null ) return;
		string bone = WeaponDrawn ? "Weapon" : Weapon.Type is 1 or 3 or 4 or 5 ? "BackWeapon" : "SideWeapon";
		if ( Renderer.TryGetBoneTransform( bone, out var transform ) ) _weaponObject.WorldTransform = transform.WithScale( 1 );
	}

	protected override void OnPreRender()
	{
		base.OnPreRender();
		UpdateWeaponPlacement();
	}
}
