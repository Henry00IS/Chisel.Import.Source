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

using UnityEngine;
using System.Collections.Generic;
using Chisel.Import.Source.VPKTools;
using System;

#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
using AeternumGames.Chisel.Decals;
#endif

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
    /// <summary>
    /// Converts Hammer Entities to Unity Objects.
    /// </summary>
    public static class VmfEntityConverter
    {
        private const float lightBrightnessScalar = 0.005f;

        /// <summary>
        /// Shadows of imported point and spot lights: none, as in Source their shadows come from the bake.
        /// </summary>
        /// <remarks>
        /// URP's shadow atlas can't hold the hundreds of lights a Source level has. light_environment keeps its
        /// shadows, since a directional light uses cascades rather than the atlas.
        /// </remarks>
        private const LightShadows kImportedLightShadows = LightShadows.None;

        /// <summary>
        /// Imports the entities and attaches them to the specified parent.
        /// </summary>
        /// <param name="parent">The parent to attach entities to.</param>
        /// <param name="world">The world to be imported.</param>
        public static void Import(GameResources gameResources, Transform parent, VmfWorld world)
        {
#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
            // create a material searcher to associate materials automatically.
            MaterialSearcher materialSearcher = new MaterialSearcher();
            HashSet<string> materialSearcherWarnings = new HashSet<string>();
#endif
            var entityStopwatch = System.Diagnostics.Stopwatch.StartNew();

            ResetSpriteCaches();
            VmfModelCollision.ResetCaches();

            // Import time per entity class, for the log
            var classTimes = new EntityClassTimes();

            // The sprite materials, prepared together first
            classTimes.Start();
            gameResources.PrepareMaterials(SpriteMaterialRequests(world));
            classTimes.End("(sprite materials)");

            // Effect meshes and Material Variants are written together at the end
            using var effectAssets = VmfEffectAssets.Together();

            // Ropes need to look up their NextKey entity, so they get a pass of their own
            classTimes.Start();
            ImportRopes(gameResources, parent, world);
            classTimes.End("(ropes)");

            // Built on first use, since only overlays name brush faces
            VmfDecalConverter.SideIndex decalSides = null;
            // Created after the loop (VmfChiselDecals.CreateAll), so their materials are written together
            List<VmfDecal> decals = null;

            // iterate through all entities.
            for (int e = 0; e < world.Entities.Count; e++)
            {
#if UNITY_EDITOR
                VmfWorldConverter.ReportProgress("Chisel: Importing Source Engine Map (3/3)", "Converting Hammer Entities To Unity Objects", e, world.Entities.Count);
#endif
                VmfEntity entity = world.Entities[e];
                classTimes.Start();

                // Classes without their own import are imported as a model (default case)
                switch (HasAnImportOfItsOwn(entity.ClassName) ? entity.ClassName : null)
                {
                    // Expanded by ImporterContextMenu.ImportInstances
                    case "func_instance":
                        break;

                    // Handled by ImportRopes
                    case "move_rope":
                    case "keyframe_rope":
                        break;

                    // Also rebuilt by ReimportLights
                    case "light_environment":
                    case "light":
                    case "light_spot":
                        ImportLight(parent, entity);
                        break;

					// https://developer.valvesoftware.com/wiki/Sky_camera
					// sky_camera places the 3D skybox, drawn behind the level by SourceSkyCamera for every camera
					case "sky_camera":
					{
						if (!TryGetEntityOrigin(entity, out Vector3 origin))
							break;
						var skyObject = new GameObject("3D Skybox (sky_camera)");
						skyObject.transform.SetParent(parent, false);
						skyObject.transform.position = origin;
						var sky = skyObject.AddComponent<SourceSkyCamera>();
						// The FGD's default scale is 16
						sky.scale = (entity.TryGetProperty("scale", out float scale) && scale > 0) ? scale : 16;
						sky.level = parent;
						sky.nearClipPlane = 2 * SourceEngineUnits.VmfInvMeters;
						// use_angles only sets the fog direction, not the sky view (SkyCamera.cpp, fogcontroller.cpp).
						// The skybox uses sky_camera's own fog, with distances divided by the scale
						// (CSkyboxView::Enable3dSkyboxFog).
#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
						var skyFog = VmfFogControllers.Read(entity, sky.scale);
						sky.fogEnabled        = skyFog.Enabled;
						sky.fogColor          = skyFog.Color;
						sky.fogColorSecondary = skyFog.ColorSecondary;
						sky.fogBlend          = skyFog.Blend;
						sky.fogDirection      = skyFog.Direction;
						sky.fogStart          = skyFog.Start;
						sky.fogEnd            = skyFog.End;
						sky.fogMaxDensity     = skyFog.MaxDensity;
#endif
						break;
					}

                    // Drawn by Chisel decals (VmfChiselDecals). With the optional decals package, infodecal is
                    // handled further down.
#if !COM_AETERNUMGAMES_CHISEL_DECALS
                    case "infodecal":
#endif
                    case "info_overlay":
                    case "info_projecteddecal":
                    {
                        decalSides ??= new VmfDecalConverter.SideIndex(world);
                        (decals ??= new List<VmfDecal>()).Add(VmfDecalConverter.Import(parent, entity, decalSides));
                        break;
                    }

					// https://developer.valvesoftware.com/wiki/Env_sprite
					// env_sprite: a camera-facing glow quad
					case "env_sprite":
					{
						// "model" is a material, as a .vmt or a legacy .spr; ImportSPR handles both
						if (!entity.TryGetProperty("model", out string spriteName) || string.IsNullOrEmpty(spriteName))
							break;

						var spriteMaterial = gameResources.ImportSPR(spriteName);
						if (spriteMaterial == null)
						{
							Debug.LogError($"Can't find sprite material {spriteName}");
							break;
						}

						var quad = GetSpriteQuad();
						if (quad == null)
							break;

						GameObject go = new GameObject(System.IO.Path.GetFileNameWithoutExtension(spriteName));
						go.SetActive(false);
						go.transform.parent = GetSpritesGroupOrCreate(parent);

						if (TryGetEntityOrigin(entity, out Vector3 origin))
							go.transform.position = origin;

						// "scale" multiplies the texture size in pixels; "angles" is unused since the
						// billboard faces the camera
						if (!entity.TryGetProperty("scale", out float spriteScale))
							spriteScale = 1.0f;

						if (!TryGetSpriteTextureSize(gameResources, spriteMaterial, spriteName, out var spriteSize))
						{
							Debug.LogError($"Can't determine the size of sprite {spriteName}");
							break;
						}

						go.transform.localScale = new Vector3(spriteSize.x * spriteScale * SourceEngineUnits.VmfInvMeters,
															  spriteSize.y * spriteScale * SourceEngineUnits.VmfInvMeters,
															  1.0f);

						// "rendercolor" tints the material and "renderamt" dims it
						if (!entity.TryGetProperty("rendercolor", out VmfVector3 renderColor))
							renderColor = new(255, 255, 255);
						if (!entity.TryGetProperty("renderamt", out float renderAmount))
							renderAmount = 255;

						var tint = new Color32((byte)Mathf.Clamp(renderColor.X, 0, 255),
											   (byte)Mathf.Clamp(renderColor.Y, 0, 255),
											   (byte)Mathf.Clamp(renderColor.Z, 0, 255),
											   (byte)Mathf.Clamp(renderAmount, 0, 255));

						go.AddComponent<MeshFilter>().sharedMesh = quad;

						var spriteRenderer = go.AddComponent<MeshRenderer>();
						spriteRenderer.sharedMaterial = GetTintedSpriteMaterial(spriteMaterial, tint);
						spriteRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
						spriteRenderer.receiveShadows = false;
						spriteRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
						spriteRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

						// Spawnflag 1 is "Start on"; a sprite without spawnflags stays on
						var startsOn = !entity.TryGetProperty("spawnflags", out int spawnFlags) || (spawnFlags & 1) != 0;

						// vbsp skips hidden entities
						go.SetActive(startsOn && !entity.IsHidden);
						break;
					}

					// https://developer.valvesoftware.com/wiki/Env_lightglow
					// env_lightglow: glare over a light that fades with distance, can be front-only, and
					// hides while its GlowProxySize sphere is occluded
					case "env_lightglow":
					{
						if (!TryGetEntityOrigin(entity, out Vector3 origin))
							break;

						var glowShader = FindEffectShader(ref lightGlowShader, kLightGlowShaderName);
						var glowTexture = GetEffectTexture(gameResources, kLightGlowMaterialName);
						if (glowShader == null || glowTexture == null)
							break;

						// The FGD's defaults
						if (!entity.TryGetProperty("HorizontalGlowSize", out float horizontalSize)) horizontalSize = 30;
						if (!entity.TryGetProperty("VerticalGlowSize", out float verticalSize)) verticalSize = 30;
						if (!entity.TryGetProperty("MinDist", out float minDist)) minDist = 500;
						if (!entity.TryGetProperty("MaxDist", out float maxDist)) maxDist = 2000;
						if (!entity.TryGetProperty("OuterMaxDist", out float outerMaxDist)) outerMaxDist = 0;
						if (!entity.TryGetProperty("GlowProxySize", out float proxySize)) proxySize = 2;
						if (!entity.TryGetProperty("HDRColorScale", out float glowColorScale)) glowColorScale = 1;

						GameObject go = new GameObject("Light Glow");
						go.SetActive(false);
						go.transform.parent = GetEffectsGroupOrCreate(parent, "Light Glows");
						go.transform.position = origin;
						go.transform.rotation = Quaternion.LookRotation(GetEntityForward(entity));

						// The sizes are half extents
						var width  = 2 * horizontalSize * SourceEngineUnits.VmfInvMeters;
						var height = 2 * verticalSize * SourceEngineUnits.VmfInvMeters;
						go.transform.localScale = new Vector3(width, height, Mathf.Max(width, height));

						go.AddComponent<MeshFilter>().sharedMesh = GetBillboardQuad();

						// Spawnflag 1 is "Visible only from front"
						var frontOnly = entity.TryGetProperty("spawnflags", out int glowFlags) && (glowFlags & 1) != 0;
						ConfigureEffectRenderer(go.AddComponent<MeshRenderer>()).sharedMaterial =
							GetGlowMaterial(glowShader, kLightGlowMaterialName, glowTexture, GetRenderColor(entity), glowColorScale,
											new Vector3(minDist, maxDist, outerMaxDist) * SourceEngineUnits.VmfInvMeters,
											proxySize * SourceEngineUnits.VmfInvMeters,
											frontOnly ? 1000.0f : 0.0f);

						// vbsp skips hidden entities
						go.SetActive(!entity.IsHidden);
						break;
					}

					// https://developer.valvesoftware.com/wiki/Point_spotlight
					// point_spotlight: a beam and a halo. Its dynamic light isn't imported; the light comes
					// from the light_spot placed with it.
					case "point_spotlight":
					{
						if (!TryGetEntityOrigin(entity, out Vector3 origin))
							break;

						var glowShader = FindEffectShader(ref lightGlowShader, kLightGlowShaderName);
						var beamShader = FindEffectShader(ref spotlightBeamShader, kSpotlightBeamShaderName);
						var beamTexture = GetEffectTexture(gameResources, kSpotlightBeamMaterialName);
						var haloTexture = GetEffectTexture(gameResources, kSpotlightHaloMaterialName);
						if (glowShader == null || beamShader == null || beamTexture == null || haloTexture == null)
							break;

						if (!entity.TryGetProperty("spotlightlength", out float beamLength)) beamLength = 500;
						if (!entity.TryGetProperty("spotlightwidth", out float beamWidth)) beamWidth = 50;
						if (!entity.TryGetProperty("HDRColorScale", out float beamColorScale)) beamColorScale = 1;

						var beamColor = GetRenderColor(entity);
						var beamIntensity = beamColorScale * (kSpotlightBeamBrightness / 255.0f);

						GameObject go = new GameObject("Spotlight");
						go.SetActive(false);
						go.transform.parent = GetEffectsGroupOrCreate(parent, "Spotlights");
						go.transform.position = origin;
						go.transform.rotation = Quaternion.LookRotation(GetEntityForward(entity));

						var beam = new GameObject("Beam");
						beam.transform.SetParent(go.transform, false);
						// x is the width, z the length; y sizes the bounds for the camera-facing rotation
						var beamWidthMeters = beamWidth * SourceEngineUnits.VmfInvMeters;
						beam.transform.localScale = new Vector3(beamWidthMeters, beamWidthMeters, beamLength * SourceEngineUnits.VmfInvMeters);
						beam.AddComponent<MeshFilter>().sharedMesh = GetBeamStrip();
						ConfigureEffectRenderer(beam.AddComponent<MeshRenderer>()).sharedMaterial =
							GetBeamMaterial(beamShader, kSpotlightBeamMaterialName, beamTexture, beamColor, beamIntensity);

						var halo = new GameObject("Halo");
						halo.transform.SetParent(go.transform, false);
						var haloSize = 2 * kSpotlightHaloScale * SourceEngineUnits.VmfInvMeters;
						halo.transform.localScale = new Vector3(haloSize, haloSize, haloSize);
						halo.AddComponent<MeshFilter>().sharedMesh = GetBillboardQuad();
						// The halo fades by twice the dot product of the beam and the view direction
						ConfigureEffectRenderer(halo.AddComponent<MeshRenderer>()).sharedMaterial =
							GetGlowMaterial(glowShader, kSpotlightHaloMaterialName, haloTexture, beamColor, beamIntensity, Vector3.zero,
											kSpotlightHaloProxySize * SourceEngineUnits.VmfInvMeters, 2.0f);

						// Spawnflag 1 is "Start On".
						var startsOn = !entity.TryGetProperty("spawnflags", out int spotlightFlags) || (spotlightFlags & 1) != 0;
						go.SetActive(startsOn && !entity.IsHidden);
						break;
					}

					// env_lensflare: up to twenty screen-space elements around a light (VmfLensFlare)
					case "env_lensflare":
					{
						if (!TryGetEntityOrigin(entity, out Vector3 origin))
							break;

						var elements = VmfLensFlare.ReadElements(entity);
						var flareShader = FindEffectShader(ref lensFlareShader, kLensFlareShaderName);
						if (elements.Count == 0 || flareShader == null)
							break;

						var textures = VmfLensFlare.TexturesOf(elements);
						var materials = new Material[textures.Count];
						for (int i = 0; i < textures.Count; i++)
						{
							var texture = GetEffectTexture(gameResources, textures[i]);
							materials[i] = VmfEffectAssets.GetBaseMaterial(textures[i], texture, flareShader, "lens flare");
						}

						// FlareType 1 is a sun flare: the angles are the sun's direction, with the pitch negated as
						// for light_environment
						var sunFlare = entity.GetInteger("FlareType") == 1;
						var attenuation = entity.GetFloat("FlareAttenuation") * SourceEngineUnits.VmfInvMeters;
						if (!entity.TryGetProperty("GlowProxySize", out float proxySize))
							proxySize = 2;
						var mesh = VmfLensFlare.GetMesh(elements, attenuation, proxySize * SourceEngineUnits.VmfInvMeters,
														entity.GetInteger("FlareStyle"), sunFlare);

						GameObject go = new GameObject("Lens Flare");
						go.SetActive(false);
						go.transform.parent = GetEffectsGroupOrCreate(parent, "Lens Flares");
						go.transform.position = origin;
						if (sunFlare)
						{
							if (!entity.TryGetProperty("angles", out VmfVector3 angles))
								angles = new(0, 0, 0);
							SourceEngineUnits.AngleVectors(new Vector3(-angles.X, angles.Y, angles.Z), out var lightDirection, out _, out _);
							go.transform.rotation = Quaternion.LookRotation(-SourceEngineUnits.Swizzle(lightDirection).normalized);
						}

						go.AddComponent<MeshFilter>().sharedMesh = mesh;
						ConfigureEffectRenderer(go.AddComponent<MeshRenderer>()).sharedMaterials = materials;

						// Spawnflag 1 is "Start on"; a missing key is 0
						go.SetActive((entity.GetInteger("spawnflags") & 1) != 0 && !entity.IsHidden);
						break;
					}

					// Particles inside the entity's brushes (VmfDustMotes); the brushes draw nothing
					case "func_dustmotes":
					case "func_dustcloud":
					{
						var brushes = new List<VmfDustMotes.HalfSpace[]>();
						foreach (var solid in entity.Solids)
						{
							var halfSpaces = VmfDustMotes.HalfSpaces(solid);
							if (halfSpaces != null)
								brushes.Add(halfSpaces);
						}
						var dustShader = FindEffectShader(ref dustMotesShader, kDustMotesShaderName);
						if (dustShader == null || !VmfDustMotes.Bounds(brushes, out var min, out var max))
							break;

						var settings = VmfDustMotes.Read(entity);
						var origin = SourceEngineUnits.Swizzle((min + max) * 0.5f) * SourceEngineUnits.VmfInvMeters;
						var mesh = VmfDustMotes.GetSpawnMesh(brushes, min, max, settings, origin, out var spawnChance);
						var material = VmfEffectAssets.GetBaseMaterial(kDustMotesMaterialName, GetEffectTexture(gameResources, kDustMotesMaterialName),
																	   dustShader, "dust");

						GameObject go = new GameObject(entity.ClassName == "func_dustcloud" ? "Dust Cloud" : "Dust Motes");
						go.SetActive(false);
						go.transform.parent = GetEffectsGroupOrCreate(parent, "Dust");
						go.transform.position = origin;
						VmfDustMotes.Configure(go.AddComponent<ParticleSystem>(), settings, mesh, spawnChance, material);
						go.SetActive(!entity.IsHidden);
						break;
					}

					default:
					{
						if (HasAnImportOfItsOwn(entity.ClassName))
						{
							Debug.LogError($"[ENTITY] {entity.ClassName} is named as having an import of its own, and has none here.");
							break;
						}
						if (TryGetModelOf(gameResources, entity, out var model, out var fromClassDefinition))
                        {
                            // The skin selects the model's material set; a missing key is skin 0
							GameObject prefab;
							try
							{
								prefab = gameResources.ImportModel(model, skin: entity.GetInteger("skin"));
							}
							catch (Exception exception)
							{
								Debug.LogError($"[ENTITY] Failed to import model {model} for {entity.ClassName} " +
											   $"(entity {entity.Id}); skipping this entity.\n{exception}");
								break;
							}
                            if (prefab == null)
                            {
                                Debug.LogError($"Can't find model {model}");
                                break;
                            }

                            var go = UnityEditor.PrefabUtility.InstantiatePrefab(prefab) as GameObject;
                            if (!go)
                                break;

                            // An FGD "studio()" model is either the real model (NPCs, items, weapons) or
                            // a Hammer-only placeholder under models/editor, which is imported inactive
                            // outside Props.
                            var isEditorPlaceholder = fromClassDefinition && IsEditorOnlyModel(model);
                            go.transform.parent = isEditorPlaceholder
                                                ? GetEditorHelpersGroupOrCreate(parent)
                                                : GetPropsGroupOrCreate(parent);

                            if (entity.TryGetProperty("disableshadows", out float disableshadows) && disableshadows > 0)
                            {
                                foreach (var mesh in go.GetComponentsInChildren<MeshRenderer>())
                                {
                                    mesh.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                                    mesh.receiveShadows = false;
                                }
                            }

                            if (!entity.TryGetProperty("angles", out VmfVector3 angles))
                                angles = new(0, 0, 0);

                            if (!entity.TryGetProperty("origin", out VmfVector3 position))
                                position = new(0, 0, 0);

                            SourceEngineUnits.SetUnityTransformWithValveCoordinates(go.transform,
                                                                                    new Vector3(angles.X, angles.Y, angles.Z),
																					new Vector3(position.X, position.Y, position.Z), SourceEntity.Model);

							// The entity selects which of the model's collision sets it uses
							ModelCollision.Use(go, VmfModelCollision.ChooseSet(gameResources, entity, model));
							// Clips only stop some movers, which are told apart by their layer
							VmfCollisionLayers.PlaceOnMoverLayer(go, gameResources.EntityClasses, entity.ClassName);

							// Editor placeholders and hidden entities are imported inactive
							if (isEditorPlaceholder || entity.IsHidden)
								go.SetActive(false);
                        }
						break;
					}

#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
                    case "infodecal":
                    {
                        // create a new decal object:
                        GameObject go = new GameObject("Decal");
                        go.transform.parent = GetDecalsGroupOrCreate(parent);

                        // set the object position:
                        if (TryGetEntityOrigin(entity, out Vector3 origin))
                            go.transform.position = origin;

                        // add the decal component:
                        ChiselDecal decal = go.AddComponent<ChiselDecal>();

                        // assign the material:
                        if (entity.TryGetProperty("texture", out string texture))
                        {
                            Material material = FindMaterial(materialSearcher, materialSearcherWarnings, texture);
                            if (material != null)
                            {
                                go.GetComponent<MeshRenderer>().sharedMaterial = material;
                                var mainTexture = material.mainTexture;
                                if (mainTexture != null)
                                {
                                    // use the texture size to determine the size of the decal.
                                    go.transform.localScale = new Vector3(mainTexture.width * 0.008f, mainTexture.height * 0.008f, 0.1f);
                                }
                            }
                        }

                        // it should be snug against a surface- so we try to find it.
                        RaycastHit raycastHit = default;
                        bool hit = false;

                        Vector3 r = Vector3.right * 0.1f;
                        Vector3 f = Vector3.forward * 0.1f;
                        Vector3 u = Vector3.up * 0.1f;

                        // try a ray cast in all world axis to find a hit.
                        if (hit = Physics.Raycast(go.transform.position - r, r, out RaycastHit hitInfo1, 0.2f))
                            raycastHit = hitInfo1;
                        if (!hit && (hit = Physics.Raycast(go.transform.position + r, -r, out RaycastHit hitInfo2, 0.2f)))
                            raycastHit = hitInfo2;
                        if (!hit && (hit = Physics.Raycast(go.transform.position - f, f, out RaycastHit hitInfo3, 0.2f)))
                            raycastHit = hitInfo3;
                        if (!hit && (hit = Physics.Raycast(go.transform.position + f, -f, out RaycastHit hitInfo4, 0.2f)))
                            raycastHit = hitInfo4;
                        if (!hit && (hit = Physics.Raycast(go.transform.position - u, u, out RaycastHit hitInfo5, 0.2f)))
                            raycastHit = hitInfo5;
                        if (!hit && (hit = Physics.Raycast(go.transform.position + u, -u, out RaycastHit hitInfo6, 0.2f)))
                            raycastHit = hitInfo6;

                        // only misses when the decal is not placed against a surface.
                        if (hit)
                        {
                            // now we have the normal of the surface to "face align" the decal.
                            go.transform.rotation = Quaternion.LookRotation(-raycastHit.normal);
                        }

                        break;
                    }
#endif
				}
                classTimes.End(entity.ClassName);
            }

            classTimes.Start();
            effectAssets.Dispose();
            classTimes.End("(effect assets written)");

            // Safe after the loop, which doesn't change any Chisel model or brush
            VmfChiselDecals chiselDecals = null;
            if (decals != null)
            {
                classTimes.Start();
                chiselDecals = new VmfChiselDecals(gameResources, VmfBrushIndex.Of(world));
                chiselDecals.CreateAll(decals);
                classTimes.End("(decals drawn)");
            }

            Debug.Log($"Source map import (entities):{entityStopwatch.Elapsed.TotalSeconds:0.0}s for {world.Entities.Count} entities" +
                      ((world.Entities.Count > 0) ? $" ({entityStopwatch.Elapsed.TotalMilliseconds / world.Entities.Count:0.0} ms/entity)" : ""));
            Debug.Log("Source map import (entity classes): " + classTimes.Report(12));
            if (chiselDecals != null)
                Debug.Log(chiselDecals.Report());
        }

        /// <summary>
        /// How long each class of entity took to import, the slowest first.
        /// </summary>
        sealed class EntityClassTimes
        {
            readonly Dictionary<string, (double seconds, int count)> times = new();
            readonly System.Diagnostics.Stopwatch watch = new();

            public void Start() => watch.Restart();

            public void End(string className)
            {
                className ??= "";
                times.TryGetValue(className, out var time);
                times[className] = (time.seconds + watch.Elapsed.TotalSeconds, time.count + 1);
            }

            public string Report(int count)
            {
                var sorted = new List<KeyValuePair<string, (double seconds, int count)>>(times);
                sorted.Sort((a, b) => b.Value.seconds.CompareTo(a.Value.seconds));
                var parts = new List<string>();
                double rest = 0;
                int restCount = 0;
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (i < count)
                        parts.Add($"{sorted[i].Key} {sorted[i].Value.seconds:0.00}s ({sorted[i].Value.count})");
                    else
                    {
                        rest += sorted[i].Value.seconds;
                        restCount += sorted[i].Value.count;
                    }
                }
                if (restCount > 0)
                    parts.Add($"the other {sorted.Count - count} classes {rest:0.00}s ({restCount})");
                return string.Join(", ", parts);
            }
        }

        /// <summary>
        /// Creates the Unity light of a light, light_spot or light_environment entity under the map's Lighting group.
		/// </summary>
		static void ImportLight(Transform parent, VmfEntity entity)
		{
			switch (entity.ClassName)
			{
            // The map's sun and outdoor ambient light. Source treats pitch as a separate
            // override for the first component of angles; negative pitch points the rays
            // down into the level. SourceEntity.Light performs that direction conversion.
            case "light_environment":
            {
                var go = new GameObject("Environment Light");
                go.SetActive(false);
                go.transform.parent = GetLightingGroupOrCreate(parent);

                var light = go.AddComponent<Light>();
                light.type = LightType.Directional;
#if UNITY_EDITOR
                light.lightmapBakeType = LightmapBakeType.Mixed;
#endif
                light.shadows = entity.GetFloat("SunSpreadAngle") > 0 ? LightShadows.Soft : LightShadows.Hard;
                // The sun has no falloff; a missing key is the FGD's "255 255 255 200"
                if (!TryGetEffectiveLight(entity, out var environmentLight))
                    environmentLight = new VmfVector4(255, 255, 255, 200);
                ConvertLightColor(environmentLight, out var lightColor, out var lightBrightness);
                light.color = lightColor;
                light.intensity = lightBrightness;

                if (!entity.TryGetProperty("angles", out VmfVector3 angles))
                    angles = new VmfVector3(0, 0, 0);
                if (entity.TryGetProperty("pitch", out float pitch))
                    angles.X = pitch;
                if (!entity.TryGetProperty("origin", out VmfVector3 position))
                    position = new VmfVector3(0, 0, 0);
                SourceEngineUnits.SetUnityTransformWithValveCoordinates(go.transform,
                    new Vector3(angles.X, angles.Y, angles.Z),
                    new Vector3(position.X, position.Y, position.Z), SourceEntity.Light);

                // VRAD gives a light_environment without _ambient half the sun's intensity (ParseLightEnvironment)
                if (!TryGetEffectiveLight(entity, "_ambient", "_ambientHDR", "_AmbientScaleHDR", out var ambient))
                    ambient = new VmfVector4(environmentLight.X, environmentLight.Y, environmentLight.Z, environmentLight.W * 0.5f);
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
                RenderSettings.ambientLight = EnvironmentAmbientLinear(ambient).gamma;

                go.SetActive(!entity.IsHidden);
                if (!entity.IsHidden)
                    RenderSettings.sun = light;
                break;
            }

            // https://developer.valvesoftware.com/wiki/Light
            // light is a point entity available in all Source games. it creates an invisible, static light source that shines in all directions.
            case "light":
            {
                // create a new light object:
                GameObject go = new GameObject("Point Light");
                go.SetActive(false);

				go.transform.parent = GetLightingGroupOrCreate(parent);

                // set the object position:
                if (TryGetEntityOrigin(entity, out Vector3 origin))
                    go.transform.position = origin;

                // add a light component:
                Light light = go.AddComponent<Light>();
                light.type = LightType.Point;
#if UNITY_EDITOR
                // Mixed rather than baked, so direct light shows before a bake; the bake adds indirect light
                light.lightmapBakeType = LightmapBakeType.Mixed;
#endif
				light.shadows = kImportedLightShadows;
				SetLightIntensityAndRange(entity, light);

				if (!entity.TryGetProperty("angles", out VmfVector3 angles))
				{
					angles = new(0, 0, 0);
					if (entity.TryGetProperty("angle", out float angle))
					{
						if (angle >= 0) angles.Y = angle;
						else if ((int)angle == -1) angles.X = -90;
						else angles.X = 90;
					}
					if (entity.TryGetProperty("pitch", out float pitch))
					{
						angles.X = pitch;
					}
				}
				if (!entity.TryGetProperty("origin", out VmfVector3 position))
                    position = new(0, 0, 0);

				// set the object position & rotation:
				SourceEngineUnits.SetUnityTransformWithValveCoordinates(light.transform, new Vector3(angles.X, angles.Y, angles.Z), new Vector3(position.X, position.Y, position.Z), SourceEntity.Light);

				// vbsp skips hidden entities
				go.SetActive(!entity.IsHidden);
				break;
            }

            // https://developer.valvesoftware.com/wiki/Light_spot
            // light_spot is a point entity available in all Source games. it is a cone-shaped, invisible light source.
            case "light_spot":
            {
                // create a new light object:
                GameObject go = new GameObject("Spot Light");
				go.SetActive(false);

				go.transform.parent = GetLightingGroupOrCreate(parent);

                // add a light component:
                Light light = go.AddComponent<Light>();
                light.type = LightType.Spot;
#if UNITY_EDITOR
                light.lightmapBakeType = LightmapBakeType.Mixed;
#endif
				light.shadows = kImportedLightShadows;
				SetLightIntensityAndRange(entity, light);

				// Source's cone, with ParseLightSpot's defaults and limits
				VmfLightFalloff.SpotAngles(entity.GetFloat("_inner_cone"), entity.GetFloat("_cone"), entity.GetFloat("_exponent"),
										   out var spotAngle, out var innerSpotAngle, out var isPointLight);
				if (isPointLight)
					light.type = LightType.Point;
				else
				{
					light.spotAngle      = spotAngle;
					light.innerSpotAngle = innerSpotAngle;
				}

                if (!entity.TryGetProperty("angles", out VmfVector3 angles))
					angles = new(0, 0, 0);

				if (!entity.TryGetProperty("origin", out VmfVector3 position))
                    position = new(0, 0, 0);

				// set the object position & rotation:
				SourceEngineUnits.SetUnityTransformWithValveCoordinates(light.transform,new Vector3(angles.X, angles.Y, angles.Z), new Vector3(position.X, position.Y, position.Z), SourceEntity.Light);
				// vbsp skips hidden entities
				go.SetActive(!entity.IsHidden);
				break;
			}

			}
		}

		/// <summary>
		/// Rebuilds only the lights of an imported map from its VMF.
		/// </summary>
		/// <param name="parent">The map's root.</param>
		/// <returns>How many lights were replaced.</returns>
		public static int ReimportLights(Transform parent, VmfWorld world)
		{
			// The group holds other objects too
			var group = GetLightingGroupOrCreate(parent);
			var removed = 0;
			for (int i = group.childCount - 1; i >= 0; i--)
			{
				var child = group.GetChild(i);
				if (!child.TryGetComponent<Light>(out _))
					continue;
				UnityEngine.Object.DestroyImmediate(child.gameObject);
				removed++;
			}
			foreach (var entity in world.Entities)
			{
				if (entity.ClassName is "light" or "light_spot" or "light_environment")
					ImportLight(parent, entity);
			}
			return removed;
		}

        private static Transform GetLightingGroupOrCreate(Transform parent)
        {
            Transform lighting = parent.Find("Lighting");
            if (lighting == null)
            {
                lighting = new GameObject("Lighting").transform;
                lighting.transform.parent = parent;
                return lighting;
            }
            return lighting;
		}

		/// <summary>
		/// Gets the lighting group transform or creates it.
		/// </summary>
		/// <param name="parent">The parent to create the lighting group under.</param>
		/// <returns>The transform of the lighting group</returns>
		private static Transform GetPropsGroupOrCreate(Transform parent)
		{
			Transform lighting = parent.Find("Props");
			if (lighting == null)
			{
				lighting = new GameObject("Props").transform;
				lighting.transform.parent = parent;
				return lighting;
			}
			return lighting;
		}

		/// <summary>
		/// Gets the sprites group transform or creates it.
		/// </summary>
		/// <param name="parent">The parent to create the sprites group under.</param>
		/// <returns>The transform of the sprites group</returns>
		private static Transform GetSpritesGroupOrCreate(Transform parent)
		{
			Transform sprites = parent.Find("Sprites");
			if (sprites == null)
			{
				sprites = new GameObject("Sprites").transform;
				sprites.transform.parent = parent;
				return sprites;
			}
			return sprites;
		}

#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
        /// <summary>
        /// Gets the decals group transform or creates it.
        /// </summary>
        /// <param name="parent">The parent to create the decals group under.</param>
        /// <returns>The transform of the decals group</returns>
        private static Transform GetDecalsGroupOrCreate(Transform parent)
        {
            Transform lighting = parent.Find("Decals");
            if (lighting == null)
            {
                lighting = new GameObject("Decals").transform;
                lighting.transform.parent = parent;
                return lighting;
            }
            return lighting;
        }
#endif
		/// <summary>
		/// Whether a model is one of Hammer's editor placeholders under models/editor, which are
		/// never rendered in game.
		/// </summary>
		private static bool IsEditorOnlyModel(string modelPath)
		{
			return !string.IsNullOrEmpty(modelPath) &&
				   modelPath.Replace('\\', '/').IndexOf("models/editor/", System.StringComparison.OrdinalIgnoreCase) >= 0;
		}

		/// <summary>Gets the editor-helpers group transform or creates it.</summary>
		private static Transform GetEditorHelpersGroupOrCreate(Transform parent)
		{
			Transform helpers = parent.Find("Editor Helpers");
			if (helpers == null)
			{
				helpers = new GameObject("Editor Helpers").transform;
				helpers.transform.parent = parent;
			}
			return helpers;
		}

		static readonly HashSet<string> s_ReportedMissingClassModels = new();

		/// <summary>
		/// The classes with a dedicated import; others are imported as a model (<see cref="TryGetModelOf"/>). Shared by
		/// Import and <see cref="ModelRequests"/> so they agree.
		/// </summary>
		public static bool HasAnImportOfItsOwn(string className)
		{
			switch (className)
			{
				case "func_instance":
				case "move_rope":
				case "keyframe_rope":
				case "light_environment":
				case "light":
				case "light_spot":
				case "sky_camera":
				case "infodecal":
				case "info_overlay":
				case "info_projecteddecal":
				case "env_sprite":
				case "env_lightglow":
				case "point_spotlight":
				case "env_lensflare":
				case "func_dustmotes":
				case "func_dustcloud":
					return true;
				default:
					return false;
			}
		}

		/// <summary>
		/// The model for an entity: its "model" key, or else the model the game's FGD gives its class (NPCs, items,
		/// weapons).
		/// </summary>
		internal static bool TryGetModelOf(GameResources gameResources, VmfEntity entity, out string model, out bool fromClassDefinition)
		{
			fromClassDefinition = false;
			if (entity.TryGetProperty("model", out model))
				return true;
			return fromClassDefinition = TryResolveClassModel(gameResources, entity.ClassName, out model);
		}

		/// <summary>
		/// The model and skin of every entity imported as a model, in import order, for GameResources.PrepareModels.
		/// </summary>
		public static List<(string model, int skin)> ModelRequests(GameResources gameResources, VmfWorld world)
		{
			var requests = new List<(string model, int skin)>();
			if (world == null)
				return requests;
			foreach (var entity in world.Entities)
			{
				if (!HasAnImportOfItsOwn(entity.ClassName) && TryGetModelOf(gameResources, entity, out var model, out _))
					requests.Add((model, entity.GetInteger("skin")));
			}
			return requests;
		}

		/// <summary>
		/// The material of every env_sprite, for GameResources.PrepareMaterials, so they are written together.
		/// </summary>
		public static List<(string entryName, bool isSprite, bool brushFace)> SpriteMaterialRequests(VmfWorld world)
		{
			var requests = new List<(string entryName, bool isSprite, bool brushFace)>();
			if (world == null)
				return requests;
			foreach (var entity in world.Entities)
			{
				// Case-sensitive, as in Import's switch
				if (entity.ClassName == "env_sprite" && entity.TryGetProperty("model", out string spriteName) && !string.IsNullOrEmpty(spriteName))
					requests.Add((GameResources.SpriteMaterialName(spriteName), true, false));
			}
			return requests;
		}

		private static bool TryResolveClassModel(GameResources gameResources, string className, out string modelPath)
		{
			modelPath = gameResources.EntityClasses.GetModel(className);
			if (!string.IsNullOrEmpty(modelPath))
				return true;

			// Only warn for classes that should have a model
			if ((className.StartsWith("npc_", System.StringComparison.OrdinalIgnoreCase) ||
				 className.StartsWith("item_", System.StringComparison.OrdinalIgnoreCase) ||
				 className.StartsWith("weapon_", System.StringComparison.OrdinalIgnoreCase)) &&
				s_ReportedMissingClassModels.Add(className))
				Debug.LogWarning($"[ENTITY] {className}: no model declared in the game's FGD, entity skipped.");
			return false;
		}

		/// <summary>
		/// Imports ropes (<see cref="VmfRope"/>) in a separate pass, since they look up their NextKey entities.
		/// <para>
		/// Source keeps distant ropes at least a pixel wide (ShouldUseFakeAA in c_rope.cpp), which a LineRenderer
		/// can't do. <see cref="VmfRopeMesh"/> puts both vertices of a pair on the centre line, and the
		/// Chisel/Source/Cable shader expands them to face the camera.
		/// </para>
		/// </summary>
		private static void ImportRopes(GameResources gameResources, Transform parent, VmfWorld world)
		{
			var links = VmfRope.Links(world.Entities);
			if (links.Count == 0)
				return;

			var textureHeights = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
			int created = 0;
			foreach (var link in links)
			{
				var settings = VmfRope.SettingsOf(link.Rope);
				var start = VmfRope.OriginOf(link.Rope);
				var hasEnd = link.End != null;
				// A dangling rope without an end starts out toward the world origin, as in Source
				var end = hasEnd ? VmfRope.OriginOf(link.End) : Vector3.zero;
				var ropeLength = VmfRope.RopeLength(start, end, hasEnd);
				var springLength = VmfRope.SpringLength(ropeLength, settings.Slack, settings.Nodes);
				var nodes = VmfRope.Settle(start, end, springLength, settings.Nodes, lockEnd: !settings.Dangling);
				var points = VmfRope.RenderPoints(nodes, settings.Subdivisions, settings.Barbed);

				// Skip ropes that collapse to a point
				var extent = 0.0f;
				for (int i = 1; i < points.Length; i++)
					extent = Mathf.Max(extent, (points[i] - points[0]).sqrMagnitude);
				if (extent < 1e-6f)
					continue;

				var positions = new Vector3[points.Length];
				for (int i = 0; i < points.Length; i++)
					positions[i] = VmfWorldConverter.Swizzle(points[i]) * SourceEngineUnits.VmfInvMeters;

				var ropeObject = new GameObject($"Rope {link.Rope.Id}");
				ropeObject.SetActive(false);
				ropeObject.transform.parent = GetRopesGroupOrCreate(parent);

				// Positioned at its first point, for vertex precision
				ropeObject.transform.position = positions[0];
				var local = new Vector3[positions.Length];
				for (int i = 0; i < positions.Length; i++)
					local[i] = ropeObject.transform.InverseTransformPoint(positions[i]);

				// Negative, because textures are imported flipped vertically
				var textureHeight = RopeTextureHeight(gameResources, settings.Material, textureHeights);
				var mesh = VmfRopeMesh.Build(local,
											 settings.Width * SourceEngineUnits.VmfInvMeters * 0.5f,
											 -VmfRope.TextureStep(ropeLength, settings, textureHeight));
				if (mesh == null)
					continue;
				mesh.name = $"Rope {link.Rope.Id}";
				ropeObject.AddComponent<MeshFilter>().sharedMesh = mesh;

				var ropeRenderer = ropeObject.AddComponent<MeshRenderer>();
				ropeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
				// Probes rather than lightmaps, since the shape depends on the camera
				ropeRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;

				var material = gameResources.ImportVMT(settings.Material);
				if (material != null)
					ropeRenderer.sharedMaterial = material;

				// vbsp skips hidden entities
				ropeObject.SetActive(!link.Rope.IsHidden);
				created++;
			}

			Debug.Log($"Imported {created} rope(s) from {links.Count} rope entities that draw one.");
		}

		/// <summary>
		/// The height in texels of a rope material's base texture, read from the VTF (GetMappingHeight in
		/// C_RopeKeyframe::FinishInit). 1 when the material can't be found.
		/// </summary>
		private static int RopeTextureHeight(GameResources gameResources, string material, Dictionary<string, int> cache)
		{
			if (cache.TryGetValue(material, out var height))
				return height;

			var vmt = gameResources.LoadVMT(material);
			var vtf = (vmt != null && !string.IsNullOrEmpty(vmt.BaseTextureName)) ? gameResources.LoadVTF(vmt.BaseTextureName) : null;
			height = (vtf != null && vtf.Height > 0) ? vtf.Height : 1;
			cache[material] = height;
			return height;
		}

		/// <summary>
		/// Gets the ropes group transform or creates it.
		/// </summary>
		private static Transform GetRopesGroupOrCreate(Transform parent)
		{
			Transform ropes = parent.Find("Ropes");
			if (ropes == null)
			{
				ropes = new GameObject("Ropes").transform;
				ropes.transform.parent = parent;
			}
			return ropes;
		}

		#region Sprites

		/// <summary>
		/// The unit quad every sprite billboard is drawn with.
		/// </summary>
		/// <remarks>
		/// Unity's built-in quad, a 1x1 centred on the origin.
		/// </remarks>
		private static Mesh spriteQuad;

		private static Mesh GetSpriteQuad()
		{
			if (spriteQuad != null)
				return spriteQuad;

			spriteQuad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
			if (spriteQuad != null)
				return spriteQuad;

			// Fallback in case the built-in resource is ever renamed
			spriteQuad = new Mesh
			{
				name      = "Sprite Quad",
				vertices  = new[] { new Vector3(-0.5f, -0.5f, 0), new Vector3( 0.5f, -0.5f, 0),
									new Vector3(-0.5f,  0.5f, 0), new Vector3( 0.5f,  0.5f, 0) },
				uv        = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) },
				triangles = new[] { 0, 2, 1, 2, 3, 1 }
			};
			spriteQuad.RecalculateNormals();
			spriteQuad.RecalculateBounds();
			return spriteQuad;
		}

		/// <summary>
		/// Tinted variants of the imported sprite materials, keyed on the tint.
		/// </summary>
		/// <remarks>
		/// Sprites share a few materials and differ only by rendercolor and renderamt.
		/// </remarks>
		private static readonly Dictionary<(Material material, Color32 tint), Material> tintedSpriteMaterials = new();

		private static Material GetTintedSpriteMaterial(Material material, Color32 tint)
		{
			if (tintedSpriteMaterials.TryGetValue((material, tint), out var tinted))
				return tinted;

			// Tinted sprites get a shared Material Variant (VmfEffectAssets)
			if (tint.r == 255 && tint.g == 255 && tint.b == 255 && tint.a == 255)
				tinted = material;
			else
			{
				// A Color property, so Unity converts the gamma-space RGB to linear and leaves alpha alone
				tinted = VmfEffectAssets.GetMaterialVariant(material, $"{tint.r} {tint.g} {tint.b} {tint.a}",
															variant => variant.SetColor(SpriteTintColor, tint)) ?? material;
			}

			tintedSpriteMaterials[(material, tint)] = tinted;
			return tinted;
		}

		private static readonly int SpriteTintColor = Shader.PropertyToID("_TintColor");

		/// <summary>
		/// Pixel dimensions per sprite material.
		/// </summary>
		private static readonly Dictionary<string, Vector2Int> spriteTextureSizes = new();

		/// <summary>
		/// The size, in texture pixels, that a sprite's "scale" is a multiplier on.
		/// </summary>
		/// <remarks>
		/// From the material's texture if it exists yet, otherwise from the VTF header.
		/// </remarks>
		private static bool TryGetSpriteTextureSize(GameResources gameResources, Material spriteMaterial, string spriteName, out Vector2Int size)
		{
			if (spriteTextureSizes.TryGetValue(spriteName, out size))
				return size.x > 0 && size.y > 0;

			size = default;

			var mainTexture = spriteMaterial != null ? spriteMaterial.mainTexture : null;
			if (mainTexture != null)
				size = new Vector2Int(mainTexture.width, mainTexture.height);
			else
			{
				var spriteVmt = gameResources.LoadSPR(spriteName);
				var baseTexture = spriteVmt != null ? spriteVmt.BaseTextureName : null;
				var vtf = !string.IsNullOrEmpty(baseTexture) ? gameResources.LoadVTF(baseTexture) : null;
				if (vtf != null)
					size = new Vector2Int(vtf.Width, vtf.Height);
			}

			spriteTextureSizes[spriteName] = size;
			return size.x > 0 && size.y > 0;
		}

		/// <summary>Releases the caches of the last import.</summary>
		public static void ReleaseImportCaches() => ResetSpriteCaches();

		/// <summary>
		/// Clears the per-import caches, since effect assets can be deleted between imports.
		/// </summary>
		private static void ResetSpriteCaches()
		{
			tintedSpriteMaterials.Clear();
			spriteTextureSizes.Clear();
			glowMaterials.Clear();
			beamMaterials.Clear();
			billboardQuad = null;
			beamStrip = null;
			effectTextures.Clear();
		}

		#endregion

		#region Light glows and spotlights

		// Hard-coded materials
		private const string kLightGlowMaterialName     = "sprites/light_glow02_add_noz"; // C_LightGlow
		private const string kSpotlightBeamMaterialName = "sprites/glow_test02";         // CPointSpotlight's beam
		private const string kSpotlightHaloMaterialName = "sprites/light_glow03";        // CPointSpotlight's halo

		private const string kLightGlowShaderName     = "Chisel/Import/LightGlow";
		private const string kSpotlightBeamShaderName = "Chisel/Import/SpotlightBeam";
		private const string kLensFlareShaderName     = "Chisel/Import/LensFlare";
		private const string kDustMotesShaderName     = "Chisel/Import/DustMotes";

		/// <summary>The material C_Func_Dust draws its particles with</summary>
		private const string kDustMotesMaterialName = "particle/sparkles";

		/// <summary>How far CPointSpotlight's halo reaches either side of the lamp, in Source units.</summary>
		private const float kSpotlightHaloScale = 60.0f;

		/// <summary>CPointSpotlight's fixed beam brightness, out of 255; renderamt doesn't affect it.</summary>
		private const float kSpotlightBeamBrightness = 64.0f;

		/// <summary>Occlusion sphere for a spotlight's halo, in Source units, so the halo doesn't show through
		/// walls.</summary>
		private const float kSpotlightHaloProxySize = 4.0f;

		private static Shader lightGlowShader;
		private static Shader spotlightBeamShader;
		private static Shader lensFlareShader;
		private static Shader dustMotesShader;
		private static Mesh billboardQuad;
		private static Mesh beamStrip;
		private static readonly Dictionary<string, Texture2D> effectTextures = new();
		private static readonly Dictionary<(Texture2D texture, Color32 tint, float intensity, Vector3 fadeDistances, float proxyRadius, float directionalFade), Material> glowMaterials = new();
		private static readonly Dictionary<(Texture2D texture, Color32 tint, float intensity), Material> beamMaterials = new();

		private static Shader FindEffectShader(ref Shader shader, string shaderName)
		{
			if (shader == null)
			{
				shader = Shader.Find(shaderName);
				if (shader == null)
					Debug.LogError($"Shader \"{shaderName}\" not found");
			}
			return shader;
		}

		/// <summary>
		/// The quad for glows, which the shader turns to face the camera.
		/// </summary>
		/// <remarks>
		/// The bounds are a unit deep, so a camera-facing glow isn't culled when seen edge-on.
		/// </remarks>
		private static Mesh GetBillboardQuad()
		{
			if (billboardQuad != null)
				return billboardQuad;

			// A shared asset
			billboardQuad = VmfEffectAssets.GetMesh("billboard quad", () =>
			{
				var mesh = new Mesh
				{
					vertices  = new[] { new Vector3(-0.5f, -0.5f, 0), new Vector3(0.5f, -0.5f, 0),
										new Vector3(-0.5f,  0.5f, 0), new Vector3(0.5f,  0.5f, 0) },
					uv        = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) },
					triangles = new[] { 0, 2, 1, 2, 3, 1 }
				};
				mesh.bounds = new Bounds(Vector3.zero, Vector3.one);
				return mesh;
			});
			return billboardQuad;
		}

		/// <summary>
		/// The strip a spotlight beam is drawn with: x runs across it and z from the lamp (0) to the far
		/// end (1). The shader turns it about that axis to face the camera.
		/// </summary>
		private static Mesh GetBeamStrip()
		{
			if (beamStrip != null)
				return beamStrip;

			beamStrip = VmfEffectAssets.GetMesh("beam strip", () =>
			{
				var mesh = new Mesh
				{
					vertices  = new[] { new Vector3(-0.5f, 0, 0), new Vector3(0.5f, 0, 0),
										new Vector3(-0.5f, 0, 1), new Vector3(0.5f, 0, 1) },
					triangles = new[] { 0, 2, 1, 2, 3, 1 }
				};
				// Rotated about its axis, the strip stays within the unit box
				mesh.bounds = new Bounds(new Vector3(0, 0, 0.5f), Vector3.one);
				return mesh;
			});
			return beamStrip;
		}

		/// <summary>
		/// The $basetexture of a hard-coded effect material, imported as a colour texture when missing.
		/// The effects use their own shaders, so only the texture is needed.
		/// </summary>
		private static Texture2D GetEffectTexture(GameResources gameResources, string materialName)
		{
			if (effectTextures.TryGetValue(materialName, out var texture))
				return texture;

			var vmt = gameResources.LoadVMT(materialName);
			var textureName = (vmt != null && !string.IsNullOrEmpty(vmt.BaseTextureName)) ? vmt.BaseTextureName : materialName;
			// Claimed as colour on import, so a new texture is imported only once
			var images = gameResources.ImportVTF(textureName, PackagePath.DefaultMaterialPaths, TextureClaim.AsColor);
			texture = (images != null && images.Length > 0) ? images[0] : null;
			if (texture == null)
				Debug.LogError($"Can't find the texture for {materialName}");
			else
				Texture2DImporter.MarkAsColor(texture);
			effectTextures[materialName] = texture;
			return texture;
		}

		/// <summary>
		/// A glow material shared by identical glows: a Material Variant of the texture's base glow material
		/// (VmfEffectAssets).
		/// </summary>
		private static Material GetGlowMaterial(Shader shader, string materialName, Texture2D texture, Color32 tint, float intensity,
												Vector3 fadeDistances, float proxyRadius, float directionalFade)
		{
			var key = (texture, tint, intensity, fadeDistances, proxyRadius, directionalFade);
			if (glowMaterials.TryGetValue(key, out var material) && material != null)
				return material;

			var glow = VmfEffectAssets.GetBaseMaterial(materialName, texture, shader, "glow");
			material = VmfEffectAssets.GetMaterialVariant(glow, FormattableString.Invariant(
							$"{tint.r} {tint.g} {tint.b} x{intensity:0.####} fade {fadeDistances.x:0.####} {fadeDistances.y:0.####} {fadeDistances.z:0.####} proxy {proxyRadius:0.####} facing {directionalFade:0.####}"),
						variant =>
						{
							variant.SetColor("_TintColor", tint);
							variant.SetFloat("_Intensity", intensity);
							variant.SetVector("_FadeDistances", fadeDistances);
							variant.SetFloat("_ProxyRadius", proxyRadius);
							variant.SetFloat("_DirectionalFade", directionalFade);
						});
			glowMaterials[key] = material;
			return material;
		}

		/// <summary>A beam material: a Material Variant of the texture's base beam material (VmfEffectAssets).</summary>
		private static Material GetBeamMaterial(Shader shader, string materialName, Texture2D texture, Color32 tint, float intensity)
		{
			var key = (texture, tint, intensity);
			if (beamMaterials.TryGetValue(key, out var material) && material != null)
				return material;

			var beam = VmfEffectAssets.GetBaseMaterial(materialName, texture, shader, "beam");
			material = VmfEffectAssets.GetMaterialVariant(beam, FormattableString.Invariant($"{tint.r} {tint.g} {tint.b} x{intensity:0.####}"),
						variant =>
						{
							variant.SetColor("_TintColor", tint);
							variant.SetFloat("_Intensity", intensity);
						});
			beamMaterials[key] = material;
			return material;
		}

		private static MeshRenderer ConfigureEffectRenderer(MeshRenderer meshRenderer)
		{
			// Additive effects: no shadows or probes
			meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
			meshRenderer.receiveShadows = false;
			meshRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
			meshRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
			return meshRenderer;
		}

		/// <summary>An entity's "rendercolor", white when it has none.</summary>
		private static Color32 GetRenderColor(VmfEntity entity)
		{
			if (!entity.TryGetProperty("rendercolor", out VmfVector3 color))
				return new Color32(255, 255, 255, 255);
			return new Color32((byte)Mathf.Clamp(color.X, 0, 255), (byte)Mathf.Clamp(color.Y, 0, 255),
							   (byte)Mathf.Clamp(color.Z, 0, 255), 255);
		}

		/// <summary>The direction an entity's "angles" point it, in Unity's axes.</summary>
		/// <remarks>
		/// Source's AngleVectors. Not for lights, which VRAD aims with the pitch inverted.
		/// </remarks>
		private static Vector3 GetEntityForward(VmfEntity entity)
		{
			if (!entity.TryGetProperty("angles", out VmfVector3 angles))
				angles = new(0, 0, 0);
			SourceEngineUnits.AngleVectors(new Vector3(angles.X, angles.Y, angles.Z), out var forward, out _, out _);
			return SourceEngineUnits.Swizzle(forward).normalized;
		}

		private static Transform GetEffectsGroupOrCreate(Transform parent, string groupName)
		{
			var group = parent.Find(groupName);
			if (group == null)
			{
				group = new GameObject(groupName).transform;
				group.parent = parent;
			}
			return group;
		}

		#endregion

		#region Light brightness

		/// <summary>
		/// The "_light" value a light is compiled with: gamma-space RGB in X/Y/Z, brightness in W.
		/// </summary>
		/// <remarks>
		/// An HDR compile uses "_lightHDR" when set, otherwise "_light", scaled by "_lightscaleHDR".
		/// </remarks>
		private static bool TryGetEffectiveLight(VmfEntity entity, out VmfVector4 light)
		{
			return TryGetEffectiveLight(entity, "_light", "_lightHDR", "_lightscaleHDR", out light);
		}

		private static bool TryGetEffectiveLight(VmfEntity entity, string ldrKey, string hdrKey, string hdrScaleKey,
		                                         out VmfVector4 light)
		{
			// Hammer writes "-1 -1 -1 1" for "same as _light"; VRAD tests for any negative component
			if (!TryGetLightKey(entity, hdrKey, out light) || light.X < 0 || light.Y < 0 || light.Z < 0 || light.W < 0)
			{
				if (!TryGetLightKey(entity, ldrKey, out light))
					return false;
			}

			// The brightness is a multiplier, so the scale folds into it
			if (entity.TryGetProperty(hdrScaleKey, out float scaleHDR))
				light.W *= scaleHDR;
			return true;
		}

		/// <summary>
		/// Reads a "_light"-style key as RGB plus brightness, from one (grey), three (RGB) or four numbers.
		/// </summary>
		/// <remarks>
		/// A missing brightness is 255. Returns a copy, since callers modify it.
		/// </remarks>
		private static bool TryGetLightKey(VmfEntity entity, string key, out VmfVector4 light)
		{
			if (entity.TryGetProperty(key, out VmfVector4 rgbBrightness))
				light = new VmfVector4(rgbBrightness.X, rgbBrightness.Y, rgbBrightness.Z, rgbBrightness.W);
			else if (entity.TryGetProperty(key, out VmfVector3 rgb))
				light = new VmfVector4(rgb.X, rgb.Y, rgb.Z, 255.0f);
			else if (entity.TryGetProperty(key, out float grey))
				light = new VmfVector4(grey, grey, grey, 255.0f);
			else
			{
				light = null;
				return false;
			}
			return true;
		}

		/// <summary>
		/// The Light.color and brightness of a light's effective "_light".
		/// </summary>
		/// <remarks>
		/// VRAD lights with pow(color / 255, 2.2) x brightness / 255. URP lights take a gamma-space color and a
		/// linear intensity, so the color is used as is and brightness / 255 becomes the intensity
		/// (<see cref="SetLightIntensityAndRange"/> for point and spot lights).
		/// </remarks>
		private static void GetLightColor(VmfEntity entity, out Color color, out float brightness)
		{
			// White at full brightness when no color is set
			if (!TryGetEffectiveLight(entity, out VmfVector4 light))
				light = new VmfVector4(255, 255, 255, 255);
			ConvertLightColor(light, out color, out brightness);
		}

		private static void ConvertLightColor(VmfVector4 light, out Color color, out float brightness)
		{
			color = new Color(Mathf.Max(0, light.X) / 255.0f, Mathf.Max(0, light.Y) / 255.0f, Mathf.Max(0, light.Z) / 255.0f);
			brightness = Mathf.Max(0, light.W) / 255.0f;
		}

		/// <summary>
		/// light_environment's sky ambient in linear colour, as VRAD reads it (LightForString in lightmap.cpp),
		/// normalised to 0-1.
		/// </summary>
		/// <remarks>
		/// Used at full strength: VRAD occludes it by tracing rays to the sky (GatherSampleAmbientSkySSE), which the
		/// probe volume bake reproduces. Until the scene is baked, interiors are over-lit.
		/// </remarks>
		public static Color EnvironmentAmbientLinear(VmfVector4 light)
		{
			var scale = Mathf.Max(0, light.W) / 255.0f;
			return new Color(Mathf.Pow(Mathf.Max(0, light.X) / 255.0f, 2.2f),
			                 Mathf.Pow(Mathf.Max(0, light.Y) / 255.0f, 2.2f),
			                 Mathf.Pow(Mathf.Max(0, light.Z) / 255.0f, 2.2f)) * scale;
		}

		#endregion

		#region Light falloff

		/// <summary>Linear brightness (1 is white) at which a light's range ends.</summary>
		/// <remarks>
		/// A longer range costs more and, without shadows, leaks further.
		/// </remarks>
		private const float lightVisibleBrightness = 0.01f;

		/// <summary>Range ceiling in Source units (~19.5 m), for performance.</summary>
		private const float lightMaxRangeUnits = 1024.0f;

		/// <summary>Range floor in Source units.</summary>
		private const float lightMinRangeUnits = 32.0f;

		/// <summary>
		/// Sets a point or spot light's color, intensity and range to match VRAD (<see cref="VmfLightFalloff"/>).
		/// </summary>
		private static void SetLightIntensityAndRange(VmfEntity entity, Light light)
		{
			GetLightColor(entity, out var color, out var brightness);
			var falloff = VmfLightFalloff.FromKeys(new VmfLightFalloff.Keys
			{
				FiftyPercentDistance = entity.GetFloat("_fifty_percent_distance"),
				ZeroPercentDistance  = entity.GetFloat("_zero_percent_distance"),
				HardFalloff          = entity.GetInteger("_hardfalloff") != 0,
				ConstantAttn         = entity.GetFloat("_constant_attn"),
				LinearAttn           = entity.GetFloat("_linear_attn"),
				QuadraticAttn        = entity.GetFloat("_quadratic_attn"),
				Distance             = entity.GetFloat("_distance"),
			});

			// The falloff fitted as an inverse square in units^2, converted to meters for URP
			var farthest = (falloff.EndFade > falloff.StartFade) ? falloff.EndFade : lightMaxRangeUnits;
			var strength = falloff.FitInverseSquare(farthest);
			light.color     = color;
			light.intensity = brightness * strength * SourceEngineUnits.VmfInvMeters * SourceEngineUnits.VmfInvMeters;

			// Range from the brightest linear channel
			var linear = color.linear;
			var brightest = Mathf.Max(linear.r, Mathf.Max(linear.g, linear.b)) * brightness;
			var reach = falloff.Reach(brightest, strength, lightVisibleBrightness);
			light.range = Mathf.Clamp(reach, lightMinRangeUnits, lightMaxRangeUnits) * SourceEngineUnits.VmfInvMeters;
		}

		#endregion

		/// <summary>
		/// A Source entity's angles as a Unity rotation, relative to angles of 0. Identity for angles of 0.
		/// <para>
		/// Not for the 3D skybox, whose view Source never rotates.
		/// </para>
		/// </summary>
		public static Quaternion SkyTurnOf(VmfVector3 angles)
		{
			SourceEngineUnits.AngleVectors(new Vector3(angles.X, angles.Y, angles.Z), out var forward, out _, out var up);
			var turned = Quaternion.LookRotation(SourceEngineUnits.Swizzle(forward), SourceEngineUnits.Swizzle(up));
			return turned * Quaternion.Inverse(Quaternion.LookRotation(Vector3.right, Vector3.up));
		}

		private static bool TryGetEntityOrigin(VmfEntity entity, out Vector3 result)
        {
            result = default;
            if (entity.TryGetProperty("origin", out VmfVector3 v))
            {
                result = VmfWorldConverter.Swizzle(v) * SourceEngineUnits.VmfInvMeters;
                return true;
            }
            return false;
        }

        private static bool TryGetEntityRotation(VmfEntity entity, out Quaternion result)
        {
            result = new Quaternion();
            bool success = false;
            if (entity.TryGetProperty("angles", out VmfVector3 angles))
            {
                result = Quaternion.Euler(-angles.X, -angles.Y + 90, angles.Z);
                success = true;
            }
            if (entity.TryGetProperty("pitch", out float pitch))
            {
                if (pitch != 0.0f)
                {
                    result.eulerAngles = new Vector3(-pitch, result.eulerAngles.y, result.eulerAngles.z);
                }
                success = true;
            }
            return success;
        }

#if COM_AETERNUMGAMES_CHISEL_DECALS // optional decals package: https://github.com/Henry00IS/Chisel.Decals
        private static Material FindMaterial(MaterialSearcher materialSearcher, HashSet<string> materialSearcherWarnings, string name)
        {
            // find the material in the unity project automatically.
            Material material;

            // try finding the fully qualified texture name with '/' replaced by '.' so 'BRICK.BRICKWALL052D'.
            string materialName = name.Replace("/", ".");
            if (materialName.Contains("."))
            {
                // try finding both 'BRICK.BRICKWALL052D' and 'BRICKWALL052D'.
                string tiny = materialName.Substring(materialName.LastIndexOf('.') + 1);
                material = materialSearcher.FindMaterial(new string[] { materialName, tiny });
                if (material == null && materialSearcherWarnings.Add(materialName))
                    Debug.Log("Chisel: Tried to find material '" + materialName + "' and also as '" + tiny + "' but it couldn't be found in the project.");
            }
            else
            {
                // only try finding 'BRICKWALL052D'.
                material = materialSearcher.FindMaterial(new string[] { materialName });
                if (material == null && materialSearcherWarnings.Add(materialName))
                    Debug.Log("Chisel: Tried to find material '" + materialName + "' but it couldn't be found in the project.");
            }

            return material;
        }
#endif
    }
}
