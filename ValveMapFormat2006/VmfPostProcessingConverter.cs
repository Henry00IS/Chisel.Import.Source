using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
using Chisel.Import.Source.VPKTools;

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
#endif

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// Recreates the look Source's HDR post processing gives a map - exposure, bloom and color
	/// correction - with the Universal Render Pipeline's post processing volumes.
	/// </summary>
	/// <remarks>
	/// Only the state a map spawns in: the inputs its logic_autos send on OnMapSpawn, and the color
	/// corrections that are enabled everywhere from the start. What triggers and relays change further
	/// into the map is not reproduced.
	/// </remarks>
	public static class VmfPostProcessingConverter
	{
		#region Spawn settings

		// Defaults of mat_autoexposure_min, mat_autoexposure_max and mat_bloomscale (viewpostprocess.cpp)
		public const float DefaultAutoExposureMin = 0.5f;
		public const float DefaultAutoExposureMax = 2.0f;
		public const float DefaultBloomScale      = 1.0f;

		/// <summary>A color correction lookup and how strongly it applies.</summary>
		public sealed class ColorCorrection
		{
			/// <summary>The lookup's file in the game, e.g. "materials/colorcorrection/name.raw".</summary>
			public string Filename;
			public float  Weight;
		}

		/// <summary>Source's post processing as a map spawns.</summary>
		public sealed class SpawnSettings
		{
			/// <summary>The auto exposure scale's range.</summary>
			public float AutoExposureMin = DefaultAutoExposureMin;
			public float AutoExposureMax = DefaultAutoExposureMax;
			public float BloomScale      = DefaultBloomScale;

			/// <summary>The color corrections that apply everywhere, in the order the map lists them.</summary>
			public readonly List<ColorCorrection> ColorCorrections = new List<ColorCorrection>();
		}

		// The networked state of an env_tonemap_controller (env_tonemap_controller.cpp)
		sealed class TonemapController
		{
			public bool  UseAutoExposureMin, UseAutoExposureMax, UseBloomScale;
			public float AutoExposureMin, AutoExposureMax, BloomScale;

			public float LastChange = float.NegativeInfinity;
			public int   Index;
		}

		/// <summary>
		/// Source's post processing settings at map spawn.
		/// </summary>
		public static SpawnSettings GetSpawnSettings(VmfWorld world)
		{
			var settings = new SpawnSettings();
			var spawnInputs = GetSpawnInputs(world);

			// A controller copies all of its state on any change (C_EnvTonemapController::OnDataChanged),
			// so the last one to change wins; on a tie, the last one in map order.
			var controllers = new Dictionary<VmfEntity, TonemapController>();
			foreach (var (input, targets) in spawnInputs)
			{
				foreach (var target in targets)
				{
					if (target.ClassName != "env_tonemap_controller")
						continue;
					if (!controllers.TryGetValue(target, out var controller) || controller == null)
						controllers[target] = controller = new TonemapController { Index = world.Entities.IndexOf(target) };

					var value = ParseFloat(input.Parameter);
					switch (input.Input.ToLowerInvariant())
					{
						case "setautoexposuremin":		controller.AutoExposureMin = value; controller.UseAutoExposureMin = true; break;
						case "setautoexposuremax":		controller.AutoExposureMax = value; controller.UseAutoExposureMax = true; break;
						case "setbloomscale":			controller.BloomScale      = value; controller.UseBloomScale      = true; break;
						case "usedefaultautoexposure":	controller.UseAutoExposureMin = controller.UseAutoExposureMax = false; break;
						case "usedefaultbloomscale":	controller.UseBloomScale = false; break;
						default: continue;
					}
					controller.LastChange = input.Delay;
				}
			}

			TonemapController inUse = null;
			foreach (var controller in controllers.Values)
			{
				if (inUse == null || controller.LastChange > inUse.LastChange ||
					(controller.LastChange == inUse.LastChange && controller.Index > inUse.Index))
					inUse = controller;
			}

			if (inUse != null)
			{
				// GetExposureRange ignores limits that aren't above zero,
				if (inUse.UseAutoExposureMin && inUse.AutoExposureMin > 0) settings.AutoExposureMin = inUse.AutoExposureMin;
				if (inUse.UseAutoExposureMax && inUse.AutoExposureMax > 0) settings.AutoExposureMax = inUse.AutoExposureMax;
				if (inUse.UseBloomScale) settings.BloomScale = inUse.BloomScale;
			}
			// and raises the maximum to the minimum when they cross.
			if (settings.AutoExposureMin > settings.AutoExposureMax)
				settings.AutoExposureMax = settings.AutoExposureMin;

			foreach (var entity in world.Entities)
			{
				// vbsp skips hidden entities
				if (entity.IsHidden || entity.ClassName != "color_correction")
					continue;

				var enabled = !(entity.TryGetProperty("StartDisabled", out float startDisabled) && startDisabled != 0);
				foreach (var (input, targets) in spawnInputs)
				{
					if (!targets.Contains(entity))
						continue;
					if (string.Equals(input.Input, "Enable", StringComparison.OrdinalIgnoreCase))
						enabled = true;
					else if (string.Equals(input.Input, "Disable", StringComparison.OrdinalIgnoreCase))
						enabled = false;
				}
				if (!enabled)
					continue;

				// Only lookups without a falloff range apply everywhere (C_ColorCorrection::ClientThink)
				entity.TryGetProperty("minfalloff", out float minFalloff);
				entity.TryGetProperty("maxfalloff", out float maxFalloff);
				if (minFalloff != -1 && maxFalloff != -1 && minFalloff != maxFalloff)
					continue;

				var filename = GetString(entity, "filename");
				if (string.IsNullOrEmpty(filename))
					continue;

				settings.ColorCorrections.Add(new ColorCorrection
				{
					Filename = filename,
					Weight   = entity.TryGetProperty("maxweight", out float maxWeight) ? maxWeight : 1.0f
				});
			}
			return settings;
		}

		// The logic_auto OnMapSpawn inputs with their target entities, in firing order
		static List<(VmfConnection Input, List<VmfEntity> Targets)> GetSpawnInputs(VmfWorld world)
		{
			var inputs = new List<(VmfConnection Input, int Order)>();
			foreach (var entity in world.Entities)
			{
				if (entity.IsHidden || entity.ClassName != "logic_auto")
					continue;

				// Connections fire in reverse map order (CBaseEntityOutput::AddEventAction)
				for (int i = entity.Connections.Count - 1; i >= 0; i--)
				{
					var connection = entity.Connections[i];
					if (string.Equals(connection.Output, "OnMapSpawn", StringComparison.OrdinalIgnoreCase))
						inputs.Add((connection, inputs.Count));
				}
			}

			return inputs.OrderBy(item => item.Input.Delay)
						 .ThenBy(item => item.Order)
						 .Select(item => (item.Input, FindTargets(world, item.Input.Target)))
						 .ToList();
		}

		// By name with an optional trailing '*', falling back to class name (CEventQueue::ServiceEvents)
		static List<VmfEntity> FindTargets(VmfWorld world, string target)
		{
			var targets = new List<VmfEntity>();
			if (string.IsNullOrEmpty(target))
				return targets;

			var prefix = target.EndsWith("*") ? target.Substring(0, target.Length - 1) : null;
			foreach (var entity in world.Entities)
			{
				if (entity.IsHidden)
					continue;
				var name = GetString(entity, "targetname");
				if (string.IsNullOrEmpty(name))
					continue;
				if ((prefix != null) ? name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
									 : string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
					targets.Add(entity);
			}

			if (targets.Count == 0)
			{
				foreach (var entity in world.Entities)
				{
					if (!entity.IsHidden && string.Equals(entity.ClassName, target, StringComparison.OrdinalIgnoreCase))
						targets.Add(entity);
				}
			}
			return targets;
		}

		// The parser types values by content, so a numeric name arrives as a number
		static string GetString(VmfEntity entity, string key)
		{
			return entity.Properties.TryGetValue(key, out var value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
		}

		static readonly Regex s_LeadingNumber = new Regex(@"^\s*[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?");

		// Like atof: the leading number, or 0
		static float ParseFloat(string text)
		{
			var match = s_LeadingNumber.Match(text ?? "");
			return (match.Success && float.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) ? value : 0;
		}

		#endregion

		#region Color correction lookup

		/// <summary>Edge length of Source's .raw color correction lookups.</summary>
		public const int SourceLookupSize = 32;

		/// <summary>
		/// Combines Source color correction lookups into a single URP lookup and its contribution.
		/// </summary>
		/// <remarks>
		/// URP samples its lookup like Source does (Engine_Post_ps2x.fxc), so a lookup of Source's size
		/// holds Source's values; other sizes are trilinearly resampled. The result is the weighted average
		/// of the lookups, with their total weight (at most 1) as the contribution.
		/// </remarks>
		/// <param name="sourceLookups">Each lookup's .raw file: <see cref="SourceLookupSize"/>^3 RGB bytes, red varying fastest.</param>
		/// <param name="weights">How strongly each lookup applies.</param>
		/// <param name="size">Edge length of the result: the pipeline's color grading lookup size.</param>
		/// <param name="contribution">How much of the lookup applies, from 0 to 1.</param>
		/// <returns>
		/// Gamma-encoded RGB triplets in URP's strip layout, <paramref name="size"/>^2 by
		/// <paramref name="size"/>: a block per blue step, red across, green up, rows from the bottom.
		/// Null when a lookup is not a .raw lookup, or when no lookup has any weight.
		/// </returns>
		public static float[] BuildLookupStrip(IReadOnlyList<byte[]> sourceLookups, IReadOnlyList<float> weights, int size, out float contribution)
		{
			contribution = 0;
			var count = sourceLookups.Count;
			for (int i = 0; i < count; i++)
			{
				if (sourceLookups[i] == null || sourceLookups[i].Length != SourceLookupSize * SourceLookupSize * SourceLookupSize * 3)
					return null;
			}

			// Weights adding up to more than one are normalized; otherwise the rest stays uncorrected
			var total = 0.0;
			for (int i = 0; i < count; i++)
				total += Math.Max(0, weights[i]);
			if (total <= 0)
				return null;
			contribution = (float)Math.Min(1, total);

			// Each lattice point's position on Source's lattice; whole numbers at Source's size
			var positions = new double[size];
			for (int i = 0; i < size; i++)
				positions[i] = i * (double)(SourceLookupSize - 1) / (size - 1);

			var width  = size * size;
			var result = new float[width * size * 3];
			for (int blue = 0; blue < size; blue++)
			{
				for (int green = 0; green < size; green++)
				{
					for (int red = 0; red < size; red++)
					{
						double sumRed = 0, sumGreen = 0, sumBlue = 0;
						for (int i = 0; i < count; i++)
						{
							var weight = Math.Max(0, weights[i]) / total;
							if (weight <= 0)
								continue;
							SampleSourceLookup(sourceLookups[i], positions[red], positions[green], positions[blue], out var lookupRed, out var lookupGreen, out var lookupBlue);
							sumRed   += lookupRed   * weight;
							sumGreen += lookupGreen * weight;
							sumBlue  += lookupBlue  * weight;
						}
						var o = (green * width + blue * size + red) * 3;
						result[o    ] = (float)sumRed;
						result[o + 1] = (float)sumGreen;
						result[o + 2] = (float)sumBlue;
					}
				}
			}
			return result;
		}

		// Trilinear sample, as Source samples at color * 31/32 + 0.5/32 (Engine_Post_ps2x.fxc).
		// Positions are in lattice steps, 0 to 31.
		static void SampleSourceLookup(byte[] lookup, double red, double green, double blue, out double outRed, out double outGreen, out double outBlue)
		{
			const int n = SourceLookupSize;
			ToLattice(red,   out var r0, out var tr);
			ToLattice(green, out var g0, out var tg);
			ToLattice(blue,  out var b0, out var tb);

			outRed = outGreen = outBlue = 0;
			for (int corner = 0; corner < 8; corner++)
			{
				int dr = corner & 1, dg = (corner >> 1) & 1, db = (corner >> 2) & 1;
				var weight = (dr == 1 ? tr : 1 - tr) * (dg == 1 ? tg : 1 - tg) * (db == 1 ? tb : 1 - tb);
				if (weight == 0)
					continue;
				var index = ((r0 + dr) + n * ((g0 + dg) + n * (b0 + db))) * 3;
				outRed   += lookup[index    ] * weight;
				outGreen += lookup[index + 1] * weight;
				outBlue  += lookup[index + 2] * weight;
			}
			outRed /= 255; outGreen /= 255; outBlue /= 255;
		}

		static void ToLattice(double position, out int index, out double fraction)
		{
			position = Math.Min(SourceLookupSize - 1, Math.Max(0, position));
			index    = Math.Min((int)position, SourceLookupSize - 2);
			fraction = position - index;
		}

		#endregion

#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
		#region Universal Render Pipeline

		/// <summary>The object that holds the map's post processing volume.</summary>
		public const string VolumeObjectName = "Post Processing";

		/// <summary>Gamma-encoded bloom threshold. Source blooms fairly dim pixels.</summary>
		public const float BloomThreshold = 0.5f;

		/// <summary>URP bloom intensity per unit of the map's bloom scale (Source's bloom is linear in it).</summary>
		public const float BloomIntensityPerScale = 0.43f;

		/// <summary>
		/// Adds a global volume with the map's exposure, fog, bloom and color correction, and enables post
		/// processing on the scene's cameras.
		/// </summary>
		/// <param name="parent">The imported map's root; null for the scene root.</param>
		/// <param name="mapName">Names the profile asset, which a re-import updates in place.</param>
		public static void Import(GameResources gameResources, Transform parent, VmfWorld world, string mapName)
		{
			var spawnSettings = GetSpawnSettings(world);
			var profile = GetOrCreateProfile(mapName);

			// URP has no auto exposure, so a renderer feature does it, before bloom as in Source
			var featureChanges = EnsureExposureFeature();
			if (featureChanges != null)
				Debug.Log("Source map import (post processing): " + featureChanges);
			var exposure = GetOrAdd<SourceExposure>(profile);
			exposure.enabled.Override(true);
			exposure.minimum.Override(spawnSettings.AutoExposureMin);
			exposure.maximum.Override(spawnSettings.AutoExposureMax);

			// URP's fog has no maximum density, so a renderer feature draws the fog (SourceFog)
			var fogFeatureChanges = VmfFogControllers.EnsureFogFeature();
			if (fogFeatureChanges != null)
				Debug.Log("Source map import (post processing): " + fogFeatureChanges);
			var fogController = VmfFogControllers.Master(world);
			var fog = VmfFogControllers.Read(fogController);
			VmfFogControllers.Apply(in fog, GetOrAdd<SourceFog>(profile));
			if (fogController != null)
				Debug.Log($"Source map import (fog): {fogController.GetText("targetname")} - " +
						  (fog.Enabled ? $"{fog.Start:0.#} m to {fog.End:0.#} m, at most {fog.MaxDensity:0.##} dense" : "off"));

			// Remove the fixed exposure written by older imports
			if (profile.TryGet(out ColorAdjustments colorAdjustments))
			{
				profile.Remove<ColorAdjustments>();
				UnityEngine.Object.DestroyImmediate(colorAdjustments, true);
			}

			var bloom = GetOrAdd<Bloom>(profile);
			bloom.threshold.Override(BloomThreshold);
			bloom.intensity.Override(BloomIntensityPerScale * spawnSettings.BloomScale);

			// Source has no tone curve; the frame clips
			var tonemapping = GetOrAdd<Tonemapping>(profile);
			tonemapping.mode.Override(TonemappingMode.None);

			// The lookup is the whole grade.
			var lookup = BuildLookupTexture(gameResources, profile, spawnSettings.ColorCorrections, mapName, out var contribution);
			var colorLookup = GetOrAdd<ColorLookup>(profile);
			colorLookup.texture.Override(lookup);
			colorLookup.contribution.Override(lookup != null ? contribution : 0);

			// Saves only this asset; SaveAssets would write every unsaved asset in the project
			EditorUtility.SetDirty(profile);
			AssetDatabase.SaveAssetIfDirty(profile);

			var volume = GetOrCreateVolume(parent, profile);
			RenderPostProcessingOnCameras(volume.gameObject.scene, volume.gameObject.layer);

			Debug.Log($"{mapName} post processing: auto exposure {spawnSettings.AutoExposureMin}-{spawnSettings.AutoExposureMax}, " +
					  $"bloom {spawnSettings.BloomScale}, color correction " +
					  (spawnSettings.ColorCorrections.Count == 0 ? "none" : string.Join(", ", spawnSettings.ColorCorrections.Select(c => $"{c.Filename} x{c.Weight}"))));
		}

		/// <summary>The compute shader used by <see cref="SourceExposureFeature"/>.</summary>
		public const string ExposureShaderPath = "Packages/com.aeternumgames.chisel.import.source/Runtime/Shaders/SourceExposure.compute";

		/// <summary>
		/// Adds <see cref="SourceExposureFeature"/> to each renderer of the active URP asset that lacks it. It only
		/// has an effect where a volume enables it.
		/// </summary>
		/// <returns>What was added, or null when nothing was.</returns>
		public static string EnsureExposureFeature()
		{
			var pipeline = UniversalRenderPipeline.asset;
			if (pipeline == null)
				return null;
			var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(ExposureShaderPath);
			if (shader == null)
			{
				Debug.LogWarning($"Source exposure: {ExposureShaderPath} is missing, the maps won't be exposed.");
				return null;
			}

			var added = new List<string>();
			foreach (var rendererData in pipeline.rendererDataList)
			{
				if (rendererData == null)
					continue;
				var existing = rendererData.rendererFeatures.OfType<SourceExposureFeature>().FirstOrDefault();
				if (existing != null)
				{
					if (existing.Shader == null)
					{
						existing.Shader = shader;
						EditorUtility.SetDirty(existing);
						AssetDatabase.SaveAssetIfDirty(existing);
					}
					continue;
				}

				var feature = ScriptableObject.CreateInstance<SourceExposureFeature>();
				feature.name   = "Source Exposure";
				feature.Shader = shader;
				AssetDatabase.AddObjectToAsset(feature, rendererData);
				AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId);

				// Updated as ScriptableRendererDataEditor does
				var serialized = new SerializedObject(rendererData);
				var features = serialized.FindProperty("m_RendererFeatures");
				var map      = serialized.FindProperty("m_RendererFeatureMap");
				features.arraySize++;
				features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = feature;
				map.arraySize++;
				map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
				serialized.ApplyModifiedProperties();
				rendererData.SetDirty();
				EditorUtility.SetDirty(rendererData);
				// Saves only this asset; SaveAssets would write every unsaved asset in the project
				AssetDatabase.SaveAssetIfDirty(rendererData);
				added.Add(rendererData.name);
			}
			if (added.Count == 0)
				return null;
			return "added the Source Exposure renderer feature to " + string.Join(", ", added);
		}

#if COM_UNITY_POSTPROCESSING
		/// <summary>
		/// Converts the Post Processing v2 volume left by an older import without requiring the original
		/// VMF. The old profile asset is kept as a fallback; the converted profile is saved beside it.
		/// </summary>
		public static bool MigrateLegacyProfile(Transform parent, string mapName)
		{
			GameObject volumeObject = null;
			if (parent != null)
			{
				var child = parent.Find(VolumeObjectName);
				if (child != null)
					volumeObject = child.gameObject;
			}
			else
			{
				volumeObject = SceneManager.GetActiveScene().GetRootGameObjects()
					.FirstOrDefault(root => root.name == VolumeObjectName);
			}
			var legacyVolume = volumeObject != null
				? volumeObject.GetComponent<UnityEngine.Rendering.PostProcessing.PostProcessVolume>() : null;
			var legacyProfile = legacyVolume != null ? legacyVolume.sharedProfile : null;
			if (legacyProfile == null)
				return false;

			// The v2 profile stored the range as luminance for a key of 0.6: [0.6 / max, 0.6 / min]
			float autoExposureMin = DefaultAutoExposureMin, autoExposureMax = DefaultAutoExposureMax;
			if (legacyProfile.TryGetSettings<UnityEngine.Rendering.PostProcessing.AutoExposure>(out var autoExposure) &&
				autoExposure != null && autoExposure.active)
			{
				autoExposureMax = 0.6f / Mathf.Pow(2, autoExposure.minLuminance.value);
				autoExposureMin = 0.6f / Mathf.Pow(2, autoExposure.maxLuminance.value);
			}

			var bloomScale = 0.0f;
			var bloomThreshold = BloomThreshold;
			if (legacyProfile.TryGetSettings<UnityEngine.Rendering.PostProcessing.Bloom>(out var legacyBloom) &&
				legacyBloom != null && legacyBloom.active)
			{
				bloomScale = legacyBloom.intensity.value;
				bloomThreshold = legacyBloom.threshold.value;
			}

			var destinationPath = PackagePath.GetOutputPath($"postprocessing/{mapName}_URP.asset");
			var profile = UnityAssets.Load<VolumeProfile>(destinationPath);
			if (profile == null)
			{
				profile = ScriptableObject.CreateInstance<VolumeProfile>();
				UnityAssets.Save(profile, destinationPath);
			}

			var featureChanges = EnsureExposureFeature();
			if (featureChanges != null)
				Debug.Log("Source map post processing: " + featureChanges);
			var exposure = GetOrAdd<SourceExposure>(profile);
			exposure.enabled.Override(true);
			exposure.minimum.Override(autoExposureMin);
			exposure.maximum.Override(autoExposureMax);
			if (profile.TryGet(out ColorAdjustments colorAdjustments))
			{
				profile.Remove<ColorAdjustments>();
				UnityEngine.Object.DestroyImmediate(colorAdjustments, true);
			}
			var bloom = GetOrAdd<Bloom>(profile);
			bloom.threshold.Override(bloomThreshold);
			bloom.intensity.Override(BloomIntensityPerScale * bloomScale);
			GetOrAdd<Tonemapping>(profile).mode.Override(TonemappingMode.None);

			var colorLookup = GetOrAdd<ColorLookup>(profile);
			// The v2 lookup is in a different color space and can't be copied; a lookup already rebuilt
			// from the VMF is kept.
			if (colorLookup.texture.value == null)
			{
				colorLookup.texture.Override(null);
				colorLookup.contribution.Override(0);
			}

			EditorUtility.SetDirty(profile);
			AssetDatabase.SaveAssetIfDirty(profile);
			var volume = GetOrCreateVolume(parent, profile);
			RenderPostProcessingOnCameras(volume.gameObject.scene, volume.gameObject.layer);
			Debug.Log($"{mapName} legacy post processing migrated to URP: auto exposure {autoExposureMin}-{autoExposureMax}, bloom {bloomScale}. " +
					  "The PPv2-baked color LUT was omitted; re-import from the VMF to rebuild it from Source data.");
			return true;
		}
#endif

		static VolumeProfile GetOrCreateProfile(string mapName)
		{
			var destinationPath = PackagePath.GetOutputPath($"postprocessing/{mapName}.asset");
			var profile = UnityAssets.Load<VolumeProfile>(destinationPath);
			if (profile != null)
				return profile;

			// Replace a Post Processing v2 profile at this path
			if (System.IO.File.Exists(destinationPath))
				AssetDatabase.DeleteAsset(UnityAssets.GetAssetPath(destinationPath).Replace(System.IO.Path.DirectorySeparatorChar, '/'));
			profile = ScriptableObject.CreateInstance<VolumeProfile>();
			UnityAssets.Save(profile, destinationPath);
			return profile;
		}

		static T GetOrAdd<T>(VolumeProfile profile) where T : VolumeComponent
		{
			// Stored inside the profile asset, as the profile inspector does
			if (!profile.TryGet(out T component))
				component = UnityEditor.Rendering.VolumeProfileFactory.CreateVolumeComponent<T>(profile, overrides: false, saveAsset: false);
			component.active = true;
			return component;
		}

		static Texture2D BuildLookupTexture(GameResources gameResources, VolumeProfile profile, List<ColorCorrection> colorCorrections, string mapName, out float contribution)
		{
			contribution = 0;
			var lookups = new List<byte[]>();
			var weights = new List<float>();
			foreach (var colorCorrection in colorCorrections)
			{
				var bytes = gameResources.LoadFileAsBytes(colorCorrection.Filename);
				if (bytes == null)
				{
					Debug.LogWarning($"{mapName}: color correction lookup {colorCorrection.Filename} not found in the game files, left out.");
					continue;
				}
				lookups.Add(bytes);
				weights.Add(colorCorrection.Weight);
			}

			// URP needs the lookup size set in the pipeline asset
			var pipeline = UniversalRenderPipeline.asset;
			var size = (pipeline != null) ? pipeline.colorGradingLutSize : SourceLookupSize;
			var pixels = (lookups.Count > 0) ? BuildLookupStrip(lookups, weights, size, out contribution) : null;
			if (lookups.Count > 0 && pixels == null && weights.Any(weight => weight > 0))
				Debug.LogWarning($"{mapName}: a color correction lookup is not a {SourceLookupSize}^3 .raw lookup, color correction left out.");

			// Stored inside the profile asset and rewritten in place
			var texture = AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(profile)).OfType<Texture2D>().FirstOrDefault();
			if (texture != null && (pixels == null || texture.width != size * size || texture.height != size))
			{
				AssetDatabase.RemoveObjectFromAsset(texture);
				UnityEngine.Object.DestroyImmediate(texture, true);
				texture = null;
			}
			if (pixels == null)
				return null;

			if (texture == null)
			{
				// Linear texture: URP refuses sRGB lookups, and the values are already gamma encoded
				texture = new Texture2D(size * size, size, TextureFormat.RGBAHalf, false, true);
				AssetDatabase.AddObjectToAsset(texture, profile);
			}
			texture.name       = $"{mapName} Color Correction";
			texture.wrapMode   = TextureWrapMode.Clamp;
			texture.filterMode = FilterMode.Bilinear;
			texture.anisoLevel = 0;

			var colors = new Color[pixels.Length / 3];
			for (int i = 0; i < colors.Length; i++)
				colors[i] = new Color(pixels[i * 3], pixels[i * 3 + 1], pixels[i * 3 + 2], 1);
			texture.SetPixels(colors);
			texture.Apply(false);
			EditorUtility.SetDirty(texture);
			return texture;
		}

		static Volume GetOrCreateVolume(Transform parent, VolumeProfile profile)
		{
			GameObject volumeObject = null;
			if (parent != null)
			{
				var existing = parent.Find(VolumeObjectName);
				if (existing != null)
					volumeObject = existing.gameObject;
			}
			else
			{
				volumeObject = SceneManager.GetActiveScene().GetRootGameObjects().FirstOrDefault(root => root.name == VolumeObjectName);
			}

			if (volumeObject == null)
			{
				volumeObject = new GameObject(VolumeObjectName);
				if (parent != null)
				{
					volumeObject.transform.SetParent(parent, false);
					volumeObject.layer = parent.gameObject.layer;
				}
			}
			RemoveBuiltInPostProcessing(volumeObject);

			if (!volumeObject.TryGetComponent(out Volume volume))
				volume = volumeObject.AddComponent<Volume>();
			volume.isGlobal      = true;
			volume.sharedProfile = profile;
			EditorUtility.SetDirty(volume);
			return volume;
		}

		// URP only applies a volume on cameras with post processing on and the volume's layer in their mask
		static void RenderPostProcessingOnCameras(Scene scene, int volumeLayer)
		{
			foreach (var root in scene.GetRootGameObjects())
			{
				foreach (var camera in root.GetComponentsInChildren<Camera>(true))
				{
					var cameraData = camera.GetUniversalAdditionalCameraData();
					if (!cameraData.renderPostProcessing)
						Debug.Log($"Turned on post processing on camera '{camera.name}' to render the map's post processing.");
					cameraData.renderPostProcessing = true;
					cameraData.volumeLayerMask |= 1 << volumeLayer;
					EditorUtility.SetDirty(cameraData);
					RemoveBuiltInPostProcessing(camera.gameObject);
				}
			}
		}

		// Removes Post Processing v2 volumes and layers, which URP doesn't render
		static void RemoveBuiltInPostProcessing(GameObject gameObject)
		{
#if COM_UNITY_POSTPROCESSING
			foreach (var component in gameObject.GetComponents<UnityEngine.Rendering.PostProcessing.PostProcessVolume>())
				UnityEngine.Object.DestroyImmediate(component);
			foreach (var component in gameObject.GetComponents<UnityEngine.Rendering.PostProcessing.PostProcessLayer>())
				UnityEngine.Object.DestroyImmediate(component);
#else
			// Without the package they are missing scripts; only removed from the volume's own object
			if (gameObject.name == VolumeObjectName)
				GameObjectUtility.RemoveMonoBehavioursWithMissingScript(gameObject);
#endif
		}

		#endregion
#endif
	}
}
