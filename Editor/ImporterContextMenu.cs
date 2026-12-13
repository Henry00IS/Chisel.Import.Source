///////////////////////////////////////////////////////////////////////////////////////////////////
// MIT License
//
// Copyright(c) 2018-2020 Henry de Jongh
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
////////////////////// https://github.com/Henry00IS/ ////////////////// http://aeternumgames.com //

#if UNITY_EDITOR

using Chisel.Components;
using Chisel.Import.Source.VPKTools;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace AeternumGames.Chisel.Import.Source.Editor
{
    public class ImporterContextMenu
    {
        static GameResources gameResources;

        /// <summary>
        /// The exception that stopped the last <see cref="ImportMap"/>, or null when it completed.
        /// </summary>
        public static Exception LastImportException { get; private set; }

		[MenuItem("GameObject/Chisel/Import/Valve Map Format 2006...")]
        private static void ImportValveMapFormat2006()
		{
            string path = EditorUtility.OpenFilePanel("Import Source Engine Map", "", "vmf");
            if (path.Length != 0)
                ImportMap(path);
        }

        /// <summary>
        /// Imports a Valve Map Format (*.vmf) file into the open scene, as the menu does. An earlier import of the
        /// same map is removed first.
        /// </summary>
        /// <param name="showErrorDialog">Show exceptions in a modal dialog. Pass false for unattended imports.
        /// Exceptions are always logged and kept in <see cref="LastImportException"/>.</param>
        /// <param name="bakeLighting">Bake the reflection probes at the end. This can take much longer than the import.</param>
        /// <returns>The new map root, or null when no path is given. After an exception it holds only what was
        /// imported before it; check <see cref="LastImportException"/>.</returns>
        public static GameObject ImportMap(string path, bool showErrorDialog = true, bool bakeLighting = true)
		{
            LastImportException = null;
            var phases = new ImportPhases();
            // TODO: have some way to set this
    	    SourceGameTitle gameTitle = SourceGameTitle.BlackMesa;

            if (gameResources == null)
			{
				var inputPaths = SourceGame.GetVPKPathsForTitle(gameTitle);

				gameResources = new();
				gameResources.InitializePaths(inputPaths);
			}
            // The game's files are only found on the first import of a session
            phases.End("game files");

	    	GameObject go = null;
            ValveMapFormat2006.SourceReflectionProbes reflectionProbes = null;
            var mapName = string.IsNullOrEmpty(path) ? null : Path.GetFileNameWithoutExtension(path);
            try
            {
                if (!string.IsNullOrEmpty(path))
                {
                    // Before anything is parsed or created, see RemovePreviousImport
                    EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Removing the previous import...", 0.0f);
                    var previousImport = RemovePreviousImport(mapName);
                    if (previousImport != null)
                        Debug.Log("Source map import (previous import): " + previousImport);
                    phases.End("previous import");

                    EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Parsing Valve Map Format File (*.vmf)...", 0.0f);
                    var importer = new ValveMapFormat2006.VmfImporter();
                    var map = importer.Import(path);
                    phases.End("parse");

                    // Layers that let clip brushes block only the movers they block in Source
                    var layerChanges = ValveMapFormat2006.VmfCollisionLayers.Ensure();
                    if (layerChanges != null)
                        Debug.Log("Source map import (collision layers): " + layerChanges);

                    // Moves textures left in the materials folder by older imports into the textures folder
                    var textureChanges = TextureFolders.MoveTexturesOutOfMaterials();
                    if (textureChanges != null)
                        Debug.Log("Source map import (textures): " + textureChanges);

                    // create parent game object to store all of the imported content.
                    go = new GameObject("Source Map - " + Path.GetFileNameWithoutExtension(path));
                    go.SetActive(false);
                    phases.End("setup");

                    Material skybox = null;
                    if (!string.IsNullOrEmpty(map.SkyName))
					{
						// A failed sky import doesn't stop the map import
						try
						{
							skybox = MaterialImporter.ImportSkybox(gameResources, map.SkyName);
						}
						catch (Exception exception)
						{
							Debug.LogError("Source map import: the sky '" + map.SkyName + "' could not be imported; the map continues without it.");
							Debug.LogException(exception);
						}
					}

                    if (skybox)
                    {
                        RenderSettings.skybox = skybox;
                        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
                    } else
                    {
                        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
                    }

                    // Without a light_environment Source has no sky light, and skybox ambient would light every interior.
                    // A dim fill stands in for the bounced light until the map is baked. Unity reads ambient colors as gamma.
                    if (!map.Entities.Exists(entity => entity.ClassName == "light_environment"))
                    {
                        const float fill = 0.3f;
                        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
                        RenderSettings.ambientSkyColor     = new Color(0.035f * fill, 0.055f * fill, 0.094f * fill).gamma;
                        RenderSettings.ambientEquatorColor = new Color(0.0505f * fill, 0.0643f * fill, 0.0873f * fill).gamma;
                        RenderSettings.ambientGroundColor  = new Color(0.0378f * fill, 0.034f * fill, 0.0303f * fill).gamma;
                    }
                    phases.End("sky");

					// create chisel model and import all of the brushes.
					EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Preparing Material Searcher...", 0.0f);
                    var worldModel = ChiselModelManager.Instance.CreateNewModel(go.transform);
                    ValveMapFormat2006.VmfProbeVolumes.MarkModelInTheBakedLighting(worldModel.gameObject);
                    // All world materials are written in one batch, with a single asset refresh
                    gameResources.PrepareMaterials(ValveMapFormat2006.VmfWorldConverter.MaterialRequests(gameResources, map), (i, count) =>
                    {
                        if (i % 32 == 0)
                            EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Importing the world's materials...", (float)i / count);
                    });
                    phases.End("world materials");
                    ValveMapFormat2006.VmfWorldConverter.Import(gameResources, worldModel, map);
                    phases.End("world brushes");

#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
                    // rebuild the world as we need the collision mesh for decals.
                    EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Rebuilding the world...", 0.5f);
                    go.SetActive(true);
                    ChiselNodeHierarchyManager.Rebuild();
#endif
                    // All entity models are imported in one batch: their materials first, then the models
                    gameResources.PrepareModels(ValveMapFormat2006.VmfEntityConverter.ModelRequests(gameResources, map), (i, count) =>
                    {
                        if (i % 8 == 0)
                            EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Importing the models...", (float)i / count);
                    });
                    phases.End("models");
                    // begin converting hammer entities to unity objects.
                    ValveMapFormat2006.VmfEntityConverter.Import(gameResources, go.transform, map);
                    phases.End("entities");
                    // func_instance includes another VMF at compile time
                    ImportInstances(gameResources, go.transform, path, map,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(path) }, 0);
                    phases.End("instances");
                    // Baked below, once the level is built
                    reflectionProbes = ValveMapFormat2006.VmfReflectionProbes.Import(go.transform, map, mapName);
                    go.AddComponent<ValveMapFormat2006.SourceWaterReflection>();
                    phases.End("reflection probes");
#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
                    // Exposure, bloom and color correction
                    ValveMapFormat2006.VmfPostProcessingConverter.Import(gameResources, go.transform, map, Path.GetFileNameWithoutExtension(path));
                    phases.End("post processing");
#endif
                }
            }
            catch (Exception ex)
            {
                EditorUtility.ClearProgressBar();
                LastImportException = ex;
                if (showErrorDialog)
                    EditorUtility.DisplayDialog("Source Engine Map Import", "An exception occurred while importing the map:\r\n" + ex.Message, "Ohno!");
                Debug.LogException(ex);
            }
            finally
            {
                if (go != null)
                {
                    // Exceptions must not leave this finally block, the catch above wouldn't handle them
                    var activateStopwatch = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        // The map is inactive during the import, so Chisel registers all brushes here at once
                        EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Activating map...", 0.9f);
                        go.SetActive(true);
                        var activateSeconds = activateStopwatch.Elapsed.TotalSeconds;

                        // Rebuild now instead of on the next update, so it's covered by the progress bar and timing
                        EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Rebuilding the world...", 0.95f);
                        activateStopwatch.Restart();
                        ChiselNodeHierarchyManager.Rebuild();
                        Debug.Log($"Source map import (activate): {activateSeconds:0.0}s, " +
                                  $"(initial CSG rebuild): {activateStopwatch.Elapsed.TotalSeconds:0.0}s");
                    }
                    catch (Exception ex)
                    {
                        LastImportException ??= ex;
                        Debug.LogException(ex);
                    }
                    phases.End("activate and CSG");

                    // Sets up the probe volume, baking set and lighting settings; the lighting bake itself is left to the user
                    try
                    {
                        var probeVolumeChanges = ValveMapFormat2006.VmfProbeVolumes.Setup(go.transform, mapName);
                        if (probeVolumeChanges != null)
                            Debug.Log("Source map import (probe volumes): " + probeVolumeChanges);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError("Source map import: " + mapName + "'s probe volume could not be set up; the map continues without it.");
                        Debug.LogException(ex);
                    }
                    phases.End("probe volumes");

                    if (reflectionProbes != null && bakeLighting)
                    {
                        EditorUtility.DisplayProgressBar("Chisel: Importing Source Engine Map", "Baking reflection probes...", 0.97f);
                        activateStopwatch.Restart();
                        ValveMapFormat2006.VmfReflectionProbes.Bake(reflectionProbes, mapName);
                        Debug.Log($"Source map import (reflection probes): {activateStopwatch.Elapsed.TotalSeconds:0.0}s");
                        phases.End("reflection probe bake");
                    }
                    Debug.Log(phases.Report(mapName));
                }
                ReleaseImportCaches();
                EditorUtility.ClearProgressBar();
            }
            return go;
        }

        /// <summary>
        /// How long each part of an import took, logged at the end.
        /// </summary>
        sealed class ImportPhases
        {
            readonly System.Diagnostics.Stopwatch total = System.Diagnostics.Stopwatch.StartNew();
            readonly System.Diagnostics.Stopwatch phase = System.Diagnostics.Stopwatch.StartNew();
            readonly List<string> parts = new();

            public void End(string name)
            {
                parts.Add($"{name} {phase.Elapsed.TotalSeconds:0.0}s");
                phase.Restart();
            }

            public string Report(string mapName) =>
                $"Source map import (phases): {mapName} {total.Elapsed.TotalSeconds:0.0}s - " + string.Join(", ", parts);
        }

        // Releases what an import cached, and closes the game's archives. The found game paths are kept.
        static void ReleaseImportCaches()
        {
            gameResources?.ReleaseImportedMaterials();
            gameResources?.ReleaseImportedModels();
            gameResources?.CloseArchives();
            ValveMapFormat2006.VmfWorldConverter.ReleaseImportCaches();
            ValveMapFormat2006.VmfEntityConverter.ReleaseImportCaches();
        }

        /// <summary>
        /// Removes an earlier import of the same map from every loaded scene.
        /// </summary>
        /// <remarks>
        /// Runs before the new import starts, so two copies are never in memory at once. Unused assets are unloaded
        /// too, because Chisel's generated meshes are DontSave and aren't freed with the hierarchy. Not undoable,
        /// since an undo record would keep the old copy alive.
        /// </remarks>
        /// <returns>What was removed, or null when no loaded scene held an earlier import of this map.</returns>
        static string RemovePreviousImport(string mapName)
        {
            var rootName = "Source Map - " + mapName;
            var removed = new List<string>();
            for (int sceneIndex = 0; sceneIndex < UnityEngine.SceneManagement.SceneManager.sceneCount; sceneIndex++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(sceneIndex);
                if (!scene.isLoaded)
                    continue;
                // GetRootGameObjects returns a copy, so destroying while iterating is safe
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (root.name != rootName)
                        continue;
                    removed.Add($"{scene.name}/{root.name} ({root.transform.childCount} children)");
                    UnityEngine.Object.DestroyImmediate(root);
                }
            }

            if (removed.Count == 0)
                return null;

            var before = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
            EditorUtility.UnloadUnusedAssetsImmediate();
            var freed = (before - UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong()) / (1024.0 * 1024.0);
            return $"removed {removed.Count} earlier import(s) of {mapName} and freed {freed:0} MB: "
                 + string.Join(", ", removed);
        }

        const int kMaxInstanceDepth = 16;

        /// <summary>
        /// Expands func_instance entities. Each included VMF gets its own Chisel model, so its IDs can't collide with
        /// the containing map's.
        /// </summary>
        /// <param name="mapPath">The map being imported. Nested instances are also looked up relative to it
        /// (<see cref="FindInstanceFile"/>).</param>
        static void ImportInstances(GameResources resources, Transform parent, string mapPath,
                                    ValveMapFormat2006.VmfWorld world, HashSet<string> ancestry, int depth)
        {
            if (world == null || depth >= kMaxInstanceDepth)
            {
                if (depth >= kMaxInstanceDepth)
                    Debug.LogWarning($"Source map instance nesting exceeded {kMaxInstanceDepth} levels in {mapPath}");
                return;
            }

            foreach (var instance in world.Entities.Where(entity =>
                         string.Equals(entity.ClassName, "func_instance", StringComparison.OrdinalIgnoreCase)))
            {
                var file = instance.GetText("file");
                if (string.IsNullOrWhiteSpace(file))
                {
                    Debug.LogWarning($"func_instance {instance.Id} has no file");
                    continue;
                }

                var instancePath = FindInstanceFile(mapPath, file);
                if (instancePath == null)
                {
                    Debug.LogWarning($"func_instance {instance.Id} could not find '{file}' from {mapPath}");
                    continue;
                }
                if (!ancestry.Add(instancePath))
                {
                    Debug.LogWarning($"Recursive func_instance include skipped: {instancePath}");
                    continue;
                }

                try
                {
                    var included = new ValveMapFormat2006.VmfImporter().Import(instancePath);
                    var instanceObject = new GameObject($"func_instance {instance.Id} {Path.GetFileNameWithoutExtension(instancePath)}");
                    instanceObject.SetActive(false);
                    instanceObject.transform.SetParent(parent, false);

                    var angles = instance.TryGetProperty("angles", out ValveMapFormat2006.VmfVector3 sourceAngles)
                        ? new Vector3(sourceAngles.X, sourceAngles.Y, sourceAngles.Z)
                        : Vector3.zero;
                    var origin = instance.TryGetProperty("origin", out ValveMapFormat2006.VmfVector3 sourceOrigin)
                        ? new Vector3(sourceOrigin.X, sourceOrigin.Y, sourceOrigin.Z)
                        : Vector3.zero;
                    SourceEngineUnits.SetUnityTransformWithValveCoordinates(
                        instanceObject.transform, angles, origin, SourceEntity.Brush);

                    var includedModel = ChiselModelManager.Instance.CreateNewModel(instanceObject.transform);
                    ValveMapFormat2006.VmfProbeVolumes.MarkModelInTheBakedLighting(includedModel.gameObject);
                    resources.PrepareMaterials(ValveMapFormat2006.VmfWorldConverter.MaterialRequests(resources, included));
                    ValveMapFormat2006.VmfWorldConverter.Import(resources, includedModel, included);
                    resources.PrepareModels(ValveMapFormat2006.VmfEntityConverter.ModelRequests(resources, included));
                    ValveMapFormat2006.VmfEntityConverter.Import(resources, instanceObject.transform, included);
                    ImportInstances(resources, instanceObject.transform, mapPath, included, ancestry, depth + 1);

                    // Hidden instances stay inactive
                    instanceObject.SetActive(!instance.IsHidden);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Failed to import func_instance {instance.Id} from {instancePath}");
                    Debug.LogException(ex);
                }
                finally
                {
                    ancestry.Remove(instancePath);
                }
            }
        }

        /// <summary>
        /// Finds the file a func_instance's "file" key names, as vbsp does (CMapFile::DeterminePath, utils/vbsp/map.cpp):
        /// with its extension replaced by .vmf, first in the map's folder, then in the folder up to and including
        /// "\maps\". Null when it's in neither.
        /// </summary>
        /// <remarks>
        /// Nested instances are looked up relative to the map, not to the instance that names them. vbsp's third
        /// location, gameinfo's InstancePath, is in the game's file system, which holds no map sources.
        /// </remarks>
        static string FindInstanceFile(string mapPath, string file)
        {
            var separator = Path.DirectorySeparatorChar;
            var name = WithVmfExtension(file).Replace('\\', '/').Replace('/', separator);
            var folder = Path.GetDirectoryName(Path.GetFullPath(mapPath));

            var besideTheMap = folder + separator + name;
            if (File.Exists(besideTheMap))
                return Path.GetFullPath(besideTheMap);

            var maps = separator + "maps" + separator;
            var folderPath = folder + separator;
            var at = folderPath.IndexOf(maps, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                var underMaps = folderPath.Substring(0, at + maps.Length) + name;
                if (File.Exists(underMaps))
                    return Path.GetFullPath(underMaps);
            }
            return null;
        }

        // As V_SetExtension: replaces the extension after the last separator. A leading dot isn't an extension.
        static string WithVmfExtension(string name)
        {
            var end = name.Length - 1;
            while (end > 0 && name[end] != '.' && name[end] != '/' && name[end] != '\\')
                end--;
            if (end > 0 && name[end] == '.')
                name = name.Substring(0, end);
            return name + ".vmf";
        }

        /// <summary>
        /// Recreates the lights of an imported map from its VMF, without importing the rest again.
        /// </summary>
        [MenuItem("Chisel/Source Importer/Reimport Map Lights...")]
        private static void ReimportMapLights()
        {
            string path = EditorUtility.OpenFilePanel("Reimport Source Engine Map Lights", "", "vmf");
            if (path.Length == 0)
                return;

            var map = new ValveMapFormat2006.VmfImporter().Import(path);
            var mapName = Path.GetFileNameWithoutExtension(path);
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var mapRoot = scene.GetRootGameObjects().FirstOrDefault(root => root.name == "Source Map - " + mapName);
            if (mapRoot == null)
            {
                Debug.LogWarning($"The active scene has no \"Source Map - {mapName}\" to reimport the lights of.");
                return;
            }

            var replaced = ValveMapFormat2006.VmfEntityConverter.ReimportLights(mapRoot.transform, map);
            Debug.Log($"{mapName}: replaced {replaced} lights with lights made from {path}.");
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(scene);
        }

#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
        /// <summary>
        /// Imports the post processing of an already imported map.
        /// </summary>
        [MenuItem("Chisel/Source Importer/Import Map Post Processing...")]
        private static void ImportMapPostProcessing()
        {
            string path = EditorUtility.OpenFilePanel("Import Source Engine Map Post Processing", "", "vmf");
            if (path.Length == 0)
                return;

            if (gameResources == null)
            {
                gameResources = new();
                gameResources.InitializePaths(SourceGame.GetVPKPathsForTitle(SourceGameTitle.BlackMesa));
            }

            var map = new ValveMapFormat2006.VmfImporter().Import(path);
            var mapName = Path.GetFileNameWithoutExtension(path);

            // The map's root object, when the active scene has one
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            Transform mapRoot = null;
            foreach (var root in scene.GetRootGameObjects())
            {
                if (root.name == "Source Map - " + mapName)
                {
                    mapRoot = root.transform;
                    break;
                }
            }

            ValveMapFormat2006.VmfPostProcessingConverter.Import(gameResources, mapRoot, map, mapName);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(scene);
        }

#if COM_UNITY_POSTPROCESSING
        /// <summary>Converts the active scene's legacy PPv2 map volume when its original VMF is unavailable.</summary>
        [MenuItem("Chisel/Source Importer/Migrate Active Scene Post Processing to URP")]
        private static void MigrateActiveScenePostProcessing()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            foreach (var root in scene.GetRootGameObjects())
            {
                var legacyVolume = root.GetComponentsInChildren<UnityEngine.Rendering.PostProcessing.PostProcessVolume>(true)
                                       .FirstOrDefault(volume => volume.sharedProfile != null);
                if (legacyVolume == null)
                    continue;

                var parent = legacyVolume.transform.parent;
                var mapName = legacyVolume.sharedProfile.name;
                if (ValveMapFormat2006.VmfPostProcessingConverter.MigrateLegacyProfile(parent, mapName))
                {
                    UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(scene);
                    return;
                }
            }
            Debug.LogWarning("No legacy Post Processing v2 volume was found in the active scene.");
        }
#endif
#endif
    }
}

#endif
