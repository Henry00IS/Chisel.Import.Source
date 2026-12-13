#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using Chisel.Import.Source.VPKTools;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// Prepares an imported map for baking Adaptive Probe Volumes: a global probe volume, a baking set for the scene,
	/// lighting settings that bake indirect light, and the models marked as contributing. Baking itself is left to
	/// Generate Lighting.
	/// </summary>
	/// <remarks>
	/// Probes rather than lightmaps, because Chisel rebuilds its meshes on every edit, and because a Chisel model is a
	/// single renderer whose lightmap Unity clamps at 4096. Sky faces are excluded from the bake per renderer
	/// (<see cref="Chisel.Core.SurfaceDestinationFlags.ExcludedFromGlobalIllumination"/>) so they don't seal the level.
	/// </remarks>
	public static class VmfProbeVolumes
	{
		public const string kProbeVolumeName = "Adaptive Probe Volume";

		/// <summary>
		/// Marks a model as contributing to baked lighting. Chisel decides per renderer from the surfaces.
		/// </summary>
		public static void MarkModelInTheBakedLighting(GameObject modelGameObject)
		{
			if (modelGameObject == null)
				return;
			var flags = GameObjectUtility.GetStaticEditorFlags(modelGameObject);
			if ((flags & StaticEditorFlags.ContributeGI) == StaticEditorFlags.ContributeGI)
				return;
			GameObjectUtility.SetStaticEditorFlags(modelGameObject, flags | StaticEditorFlags.ContributeGI);
		}

		/// <summary>
		/// Sets up what a bake needs, and returns a description of the changes for the import log.
		/// </summary>
		public static string Setup(Transform mapRoot, string mapName)
		{
			if (mapRoot == null || string.IsNullOrEmpty(mapName))
				return null;
			var changes = new List<string>();

			// One global volume; dilation and virtual offset handle the space around the level
			if (mapRoot.Find(kProbeVolumeName) == null)
			{
				var volumeObject = new GameObject(kProbeVolumeName);
				volumeObject.transform.SetParent(mapRoot, false);
				var volume = volumeObject.AddComponent<ProbeVolume>();
				volume.mode = ProbeVolume.Mode.Global;
				changes.Add("a global probe volume");
			}

			EnsureLightingSettings(mapName, out var lightingNote);
			if (lightingNote != null)
				changes.Add(lightingNote);

			var set = EnsureBakingSet(mapName, out var bakingSetNote);
			if (bakingSetNote != null)
				changes.Add(bakingSetNote);

			if (changes.Count == 0)
				return null;
			return string.Join(", ", changes) + (set == null ? "; bake with Generate Lighting once the scene is saved"
			                                                 : "; bake with Generate Lighting");
		}

		/// <summary>
		/// The scene's lighting settings: baked GI with Baked Indirect mixed lighting, no realtime GI. Mixed lights
		/// stay realtime for direct light, and the bake adds the bounce.
		/// </summary>
		/// <remarks>
		/// Unity's default settings don't work here: with bakedGI off nothing bakes, and Shadowmask only has four
		/// occlusion channels, so lights that don't fit become fully baked and give no realtime light. The map gets its
		/// own asset rather than editing a shared one, and every change is reported.
		/// </remarks>
		/// <param name="note">The changes for the import log; null when nothing changed.</param>
		static LightingSettings EnsureLightingSettings(string mapName, out string note)
		{
			note = null;
			var path = PackagePath.GetAssetPath($"maps/{mapName}/{mapName} lighting.asset").Replace('\\', '/');

			LightingSettings current = null;
			try { current = Lightmapping.lightingSettings; } catch (System.Exception) { }

			var settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(path);
			var changes = new List<string>();
			if (settings == null)
			{
				settings = new LightingSettings { name = mapName + " lighting" };
#if !UNITY_7000_0_OR_NEWER
				// Only on creation; an existing asset keeps its lightmapper. From Unity 7 the Graphics settings'
				// default light baker decides
				settings.lightmapper = LightingSettings.Lightmapper.ProgressiveGPU;
#endif
				EnsureFolderOf(path);
				AssetDatabase.CreateAsset(settings, path);
				changes.Add("created");
			}

			if (!settings.bakedGI)
			{
				settings.bakedGI = true;
				changes.Add("baked GI switched on");
			}
#if !UNITY_6000_7_OR_NEWER
			if (settings.realtimeGI)
			{
				settings.realtimeGI = false;
				changes.Add("realtime GI switched off");
			}
#endif
			if (settings.mixedBakeMode != MixedLightingMode.IndirectOnly)
			{
				changes.Add($"mixed lighting {settings.mixedBakeMode} -> Baked Indirect");
				settings.mixedBakeMode = MixedLightingMode.IndirectOnly;
			}
			if (changes.Count > 0)
			{
				EditorUtility.SetDirty(settings);
				AssetDatabase.SaveAssetIfDirty(settings);
			}

			if (current != settings)
			{
				Lightmapping.lightingSettings = settings;
				changes.Add(current == null ? "assigned to the scene"
										    : $"assigned to the scene in place of '{current.name}'");
			}

			if (changes.Count == 0)
				return settings;
			note = $"lighting settings '{settings.name}' ({string.Join(", ", changes)})";
			// Lights classified by a bake under the old mode stay dark until the baked data is cleared. It isn't
			// cleared here, so a re-import doesn't discard a good bake.
			if (changes.Exists(change => change.StartsWith("mixed lighting")))
				note += "; the previous bake classified lights under the old mode - "
					  + "clear it with Lighting > Generate Lighting > Clear Baked Data or those lights stay dark";
			return settings;
		}

		/// <summary>
		/// The scene's baking set. An existing one is kept; an unsaved scene has no GUID and gets none.
		/// </summary>
		static ProbeVolumeBakingSet EnsureBakingSet(string mapName, out string note)
		{
			note = null;
			var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
			var sceneGuid = string.IsNullOrEmpty(scene.path) ? null : AssetDatabase.AssetPathToGUID(scene.path);
			if (string.IsNullOrEmpty(sceneGuid))
			{
				note = "no baking set yet (the scene has never been saved)";
				return null;
			}

			foreach (var guid in AssetDatabase.FindAssets("t:ProbeVolumeBakingSet"))
			{
				var found = AssetDatabase.LoadAssetAtPath<ProbeVolumeBakingSet>(AssetDatabase.GUIDToAssetPath(guid));
#if UNITY_7000_0_OR_NEWER
				if (found == null || !found.scenesInBakingSet.Contains(new GUID(sceneGuid)))
#else
				if (found == null || !found.sceneGUIDs.Contains(sceneGuid))
#endif
					continue;
				// Often created by Unity; configured anyway, and the change is logged
				if (ConfigureForALevelBuiltFromSolids(found))
				{
					EditorUtility.SetDirty(found);
					AssetDatabase.SaveAssetIfDirty(found);
					note = "dilation switched on for the existing baking set";
				}
				return found;
			}

			var path = PackagePath.GetAssetPath($"maps/{mapName}/{mapName} probe volumes.asset").Replace('\\', '/');
			var set = ScriptableObject.CreateInstance<ProbeVolumeBakingSet>();
			EnsureFolderOf(path);
			AssetDatabase.CreateAsset(set, path);
#if UNITY_7000_0_OR_NEWER
			if (!set.TryAddScene(new GUID(sceneGuid)))
#else
			if (!set.TryAddScene(sceneGuid))
#endif
			{
				AssetDatabase.DeleteAsset(path);
				note = "no baking set (the scene would not join one)";
				return null;
			}
			var configured = ConfigureForALevelBuiltFromSolids(set);
			EditorUtility.SetDirty(set);
			AssetDatabase.SaveAssetIfDirty(set);
			note = configured ? "a baking set with dilation switched on" : "a baking set";
			return set;
		}

		/// <summary>
		/// Configures a baking set for a level built from solids. Returns whether anything changed.
		/// </summary>
		/// <remarks>
		/// Probes inside walls bake as invalid. Dilation fills them from valid neighbours, otherwise surfaces sampling
		/// them render black; Unity leaves it off by default. Uses <see cref="SerializedObject"/> because
		/// <c>ProbeVolumeBakingSet.settings</c> is internal.
		/// </remarks>
		public static bool ConfigureForALevelBuiltFromSolids(ProbeVolumeBakingSet set)
		{
			if (set == null)
				return false;
			var serialized = new SerializedObject(set);
			var changed = false;

			var enableDilation = serialized.FindProperty("settings.dilationSettings.enableDilation");
			if (enableDilation != null && !enableDilation.boolValue)
			{
				enableDilation.boolValue = true;
				changed = true;
			}

			var search = serialized.FindProperty("settings.virtualOffsetSettings.searchMultiplier");
			if (search != null && search.floatValue < kSearchMultiplier)
			{
				search.floatValue = kSearchMultiplier;
				changed = true;
			}

			if (changed)
				serialized.ApplyModifiedProperties();
			return changed;
		}

		/// <summary>
		/// How far virtual offset searches, as a fraction of the brick size. Unity's default of 0.2 is too short to get
		/// out of a wall; larger values risk pushing probes through thin walls into the next room.
		/// </summary>
		const float kSearchMultiplier = 0.5f;

		static void EnsureFolderOf(string assetPath)
		{
			var folder = System.IO.Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
			if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder))
				return;
			var parts = folder.Split('/');
			var built = parts[0];
			for (int i = 1; i < parts.Length; i++)
			{
				var next = built + "/" + parts[i];
				if (!AssetDatabase.IsValidFolder(next))
					AssetDatabase.CreateFolder(built, parts[i]);
				built = next;
			}
		}
	}
}
#endif
