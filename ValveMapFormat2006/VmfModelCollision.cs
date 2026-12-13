using System;
using System.Collections.Generic;
using System.IO;
using Chisel.Import.Source.VPKTools;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// Chooses which of its model's collision sets (<see cref="ModelCollisionSet"/>) an entity uses, following how
	/// Source creates each entity's physics. Classes are identified by their FGD declarations.
	/// <list type="number">
	/// <item><c>prop_static</c> collides unless its "solid" is 0; <c>prop_detail</c> never does.</item>
	/// <item>Filters and NPCs have none. NPCs collide with a movement hull, which is not imported.</item>
	/// <item>Ragdolls collide with every solid on its bone.</item>
	/// <item><c>prop_dynamic_ornament</c> is never solid.</item>
	/// <item>Dynamic props have none when "solid" is 0. A model with several solids uses bone followers unless
	/// "DisableBoneFollowers" is set; followers stay solid with spawnflag 256, which only disables the prop itself
	/// (CDynamicProp::Spawn, CreateBoneFollowers).</item>
	/// <item>Everything else uses the model's first solid.</item>
	/// </list>
	/// Not imported: "solid" 2 (a bounding box) keeps the model's own solid, and followers are made for every solid
	/// rather than only the bones the model's keyvalues name.
	/// </summary>
	public static class VmfModelCollision
	{
		// SF_DYNAMICPROP_DISABLE_COLLISION
		const int kDynamicPropDisableCollision = 256;

		static readonly Dictionary<string, int> s_SolidCounts = new(StringComparer.OrdinalIgnoreCase);

		/// <summary>Clears the cached solid counts.</summary>
		public static void ResetCaches()
		{
			s_SolidCounts.Clear();
		}

		public static ModelCollisionSet ChooseSet(GameResources gameResources, VmfEntity entity, string model)
		{
			return ChooseSet(gameResources.EntityClasses, entity, () => SolidCount(gameResources, model));
		}

		/// <param name="modelSolidCount">The number of solids in the model's .phy. Only called when needed.</param>
		public static ModelCollisionSet ChooseSet(FgdEntityClasses classes, VmfEntity entity, Func<int> modelSolidCount)
		{
			var className = entity.ClassName;

			// vbsp compares these case-sensitively
			if (className == "prop_static" || className == "static_prop")
				return (entity.GetInteger("solid") == 0) ? ModelCollisionSet.None : ModelCollisionSet.Prop;
			if (className == "prop_detail" || className == "detail_prop")
				return ModelCollisionSet.None;

			var kind = classes.GetKind(className);
			if (kind == FgdClassKind.Filter || kind == FgdClassKind.NPC || classes.DerivesFrom(className, "BaseNPC"))
				return ModelCollisionSet.None;

			if (IsClass(className, "prop_ragdoll") || IsClass(className, "physics_prop_ragdoll") || IsClass(className, "prop_ragdoll_attached"))
				return ModelCollisionSet.Ragdoll;
			if (IsClass(className, "prop_dynamic_ornament"))
				return ModelCollisionSet.None;

			if (IsClass(className, "prop_dynamic") || IsClass(className, "dynamic_prop") || IsClass(className, "prop_dynamic_override") ||
				classes.DerivesFrom(className, "prop_dynamic_base"))
			{
				if (entity.GetInteger("solid") == 0)
					return ModelCollisionSet.None;
				if (entity.GetInteger("DisableBoneFollowers") == 0 && modelSolidCount() > 1)
					return ModelCollisionSet.Ragdoll;
				if ((entity.GetInteger("spawnflags") & kDynamicPropDisableCollision) != 0)
					return ModelCollisionSet.None;
			}
			return ModelCollisionSet.Prop;
		}

		// Entity class names are case-insensitive in the game
		static bool IsClass(string className, string name)
		{
			return string.Equals(className, name, StringComparison.OrdinalIgnoreCase);
		}

		// The number of solids in the model's .phy
		static int SolidCount(GameResources gameResources, string model)
		{
			if (s_SolidCounts.TryGetValue(model, out var count))
				return count;

			var entry = gameResources.GetEntry(Path.ChangeExtension(model, PackagePath.ExtensionPHY));
			count = (entry != null) ? (gameResources.LoadPHY(entry)?.Solids.Count ?? 0) : 0;
			s_SolidCounts[model] = count;
			return count;
		}
	}
}
