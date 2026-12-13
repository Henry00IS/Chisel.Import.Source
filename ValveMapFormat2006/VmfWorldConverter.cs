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

using Chisel.Components;
using Chisel.Core;
using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using Chisel.Import.Source.VPKTools;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
    /// <summary>
    /// Converts a Hammer Map to Chisel Brushes.
    /// </summary>
    public static class VmfWorldConverter
	{
		private struct DisplacementSide
		{
			public VmfSolidSide side;
			public ChiselSurface surface;
			public int descriptionIndex;
		}

		public static Vector3 Swizzle(Vector3 input) 
		{
			return SourceEngineUnits.Swizzle(input);
		}
        public static Vector3 Swizzle(VmfVector3 input)
		{
			var inputV = new Vector3(input.X, input.Y, input.Z);
			return SourceEngineUnits.Swizzle(inputV);
		}

		// DisplayProgressBar repaints the editor, which costs more than the work per solid, so it is throttled
		const double kProgressIntervalSeconds = 0.1;
		static readonly System.Diagnostics.Stopwatch s_ProgressTimer = System.Diagnostics.Stopwatch.StartNew();
		static double s_NextProgressUpdate;

		internal static void ReportProgress(string title, string message, int index, int total)
		{
#if UNITY_EDITOR
			var now = s_ProgressTimer.Elapsed.TotalSeconds;
			if (index > 0 && index < total - 1 && now < s_NextProgressUpdate)
				return;
			s_NextProgressUpdate = now + kProgressIntervalSeconds;
			UnityEditor.EditorUtility.DisplayProgressBar(title, $"{message} ({index + 1} / {total})...", (total <= 0) ? 0f : index / (float)total);
#endif
		}

		// Reading the texture loads it, and few materials are shared by many sides, so sizes are cached per import
		const int kDefaultTextureSize = 256;
		static readonly int kMainTexPropertyID = Shader.PropertyToID("_BaseMap");
		static readonly Dictionary<Material, Vector2Int> s_TextureSizes = new();

		/// <summary>Releases the material cache of the last import.</summary>
		public static void ReleaseImportCaches() => s_TextureSizes.Clear();

		static void GetTextureSize(Material material, out int width, out int height)
		{
			if (material == null)
			{
				width = height = kDefaultTextureSize;
				return;
			}
			if (!s_TextureSizes.TryGetValue(material, out var size))
			{
				size = new Vector2Int(kDefaultTextureSize, kDefaultTextureSize);
				if (material.HasProperty(kMainTexPropertyID) &&
					material.mainTexture != null)
					size = new Vector2Int(material.mainTexture.width, material.mainTexture.height);
				s_TextureSizes[material] = size;
			}
			width = size.x;
			height = size.y;
		}

		static decimal Sqrt(decimal x, decimal epsilon = 0.000000000000000001M)
		{
			var current = (decimal)math.sqrt((double)x);
			decimal previous;
			do
			{
				previous = current;
				if (previous == 0.0M) return 0;
				current = (previous + x / previous) / 2;
			} while (Math.Abs(previous - current) > epsilon);
			return current;
		}

		public static UnityEngine.Plane VmfPointsToUnityPlane(VmfPlane input)
		{
			//*
			var p0 = Swizzle(input.P1);
			var p1 = Swizzle(input.P2);
			var p2 = Swizzle(input.P3);

			var p0x = (decimal)p0.x;
			var p0y = (decimal)p0.y;
			var p0z = (decimal)p0.z;

			var p1x = (decimal)p1.x;
			var p1y = (decimal)p1.y;
			var p1z = (decimal)p1.z;

			var p2x = (decimal)p2.x;
			var p2y = (decimal)p2.y;
			var p2z = (decimal)p2.z;

			var ax = p0x;
			var ay = p0y;
			var az = p0z;

			var bx = p1x;
			var by = p1y;
			var bz = p1z;

			var cx = p2x;
			var cy = p2y;
			var cz = p2z;

			var abx = (bx - ax);
			var aby = (by - ay);
			var abz = (bz - az);

			var acx = (cx - ax);
			var acy = (cy - ay);
			var acz = (cz - az);

			var normalx = aby * acz - abz * acy;
			var normaly = abz * acx - abx * acz;
			var normalz = abx * acy - aby * acx;

			var sqrmagnitude	= (normalx * normalx) + (normaly * normaly) + (normalz * normalz);
			var magnitude		= Sqrt(sqrmagnitude);

			normalx /= magnitude;
			normaly /= magnitude;
			normalz /= magnitude;

			var a = normalx;
			var b = normaly;
			var c = normalz;
			var d = (float)(((normalx * p1x) + (normaly * p1y) + (normalz * p1z)) * (Decimal)SourceEngineUnits.VmfInvMeters);

			UnityEngine.Plane plane = new()
			{
				distance = d * (SourceEngineUnits.InvertPlanes ? 1 : -1),
				normal = new Vector3((float)a, (float)b, (float)c) * (SourceEngineUnits.InvertPlanes ? -1 : 1)
			};
			return plane;
		}

		// Source axes to Unity axes in double precision (swaps y and z)
		static double3 SwizzleD(VmfVector3 input) { return new double3(input.X, input.Z, input.Y); }

		// 1.22 / 64, the same scale VmfPointsToUnityPlane uses
		static readonly double kInvMeters = (double)(decimal)SourceEngineUnits.VmfInvMeters;

		/// <summary>
		/// The pivot of a brush: the average of its sides' plane points in Unity units, rounded to float before the
		/// planes are made local to it (<see cref="LocalPlaneOf"/>), so the rounding cannot move the brush.
		/// </summary>
		public static float3 PivotOf(VmfSolid solid)
		{
			var sum = double3.zero;
			foreach (var side in solid.Sides)
				sum += SwizzleD(side.Plane.P1) + SwizzleD(side.Plane.P2) + SwizzleD(side.Plane.P3);
			return (float3)(sum / (solid.Sides.Count * 3) * kInvMeters);
		}

		/// <summary>
		/// A side's plane relative to the pivot, for ChiselBrushDefinition.SetPlanes: computed in double from the
		/// side's points and rounded to float once. Oriented like <see cref="VmfPointsToUnityPlane"/>.
		/// </summary>
		public static float4 LocalPlaneOf(VmfPlane input, float3 pivot)
		{
			var origin = (double3)pivot;
			var a = SwizzleD(input.P1) * kInvMeters - origin;
			var b = SwizzleD(input.P2) * kInvMeters - origin;
			var c = SwizzleD(input.P3) * kInvMeters - origin;
			var normal = math.normalize(math.cross(b - a, c - a));
			var sign = SourceEngineUnits.InvertPlanes ? -1.0 : 1.0;
			return new float4((float3)(normal * sign), (float)(-math.dot(normal, b) * sign));
		}

		// Gives a brush its sides' planes, local to its pivot, with one surface per plane in side order
		static float4[] GivePlanes(ChiselBrushComponent brush, VmfSolid solid, float3 pivot, ChiselSurface[] planeSurfaces)
		{
			var localPlanes = new float4[solid.Sides.Count];
			for (int j = 0; j < localPlanes.Length; j++)
				localPlanes[j] = LocalPlaneOf(solid.Sides[j].Plane, pivot);
			brush.surfaceArray = new ChiselSurfaceArray();
			brush.surfaceArray.EnsureSize(localPlanes.Length);
			for (int j = 0; j < localPlanes.Length; j++)
				brush.surfaceArray.surfaces[j] = planeSurfaces[j];
			brush.definition.SetPlanes(localPlanes);
			return localPlanes;
		}

        /// <summary>
        /// Imports the specified world into the Chisel model.
        /// </summary>
        /// <param name="model">The model to import into.</param>
        /// <param name="world">The world to be imported.</param>
        public static void Import(GameResources gameResources, ChiselModelComponent model, VmfWorld world)
        {
            // create a material searcher to associate materials automatically.
            MaterialSearcher materialSearcher = new MaterialSearcher();
            HashSet<string> materialSearcherWarnings = new HashSet<string>();
			List<DisplacementSide> DisplacementSurfaces = new List<DisplacementSide>();

			s_TextureSizes.Clear();
			var importStopwatch = System.Diagnostics.Stopwatch.StartNew();

			// Brushes that aren't world geometry (triggers, clips, hints...) go to separate models
			var brushModels = new VmfBrushModels(model != null ? model.transform.parent : null);
			// The world (or an instance's world) never moves
			if (model != null)
				VmfBrushModels.SetStatic(model.gameObject, moves: false);

			// The brush and surface of each side, for decals
			var brushIndex = VmfBrushIndex.Begin(world);

			// iterate through all world solids.
			for (int i = 0; i < world.Solids.Count; i++)
            {
#if UNITY_EDITOR
                ReportProgress("Chisel: Importing Source Engine Map (1/3)", "Converting Hammer Solids To Chisel Brushes", i, world.Solids.Count);
#endif
				try
				{
					VmfSolid solid = world.Solids[i];
					var (role, roleName) = VmfBrushContents.RoleOf(null, VmfBrushContents.SideMaterialsOf(solid), gameResources.GetMaterialContents);


					// prepare for any displacements.
					DisplacementSurfaces.Clear();

					// prepare for uv calculations of clip planes after cutting.
					var planes = new float4[solid.Sides.Count];
					var planeSurfaces = new ChiselSurface[solid.Sides.Count];
					var sideDrawn = new bool[solid.Sides.Count];

					var center = Vector3.zero;
					for (int j = 0; j < solid.Sides.Count; j++)
					{
						center.x += solid.Sides[j].Plane.P1.X;
						center.y += solid.Sides[j].Plane.P1.Y;
						center.z += solid.Sides[j].Plane.P1.Z;

						center.x += solid.Sides[j].Plane.P2.X;
						center.y += solid.Sides[j].Plane.P2.Y;
						center.z += solid.Sides[j].Plane.P2.Z;

						center.x += solid.Sides[j].Plane.P3.X;
						center.y += solid.Sides[j].Plane.P3.Y;
						center.z += solid.Sides[j].Plane.P3.Z;
					}
					center /= (float)(solid.Sides.Count * 3);

					var unfixedOrigin = center;
					center = Swizzle(center) * SourceEngineUnits.VmfInvMeters;

					bool enabled = true;

					// compute all the sides of the brush that will be clipped.
					for (int j = solid.Sides.Count; j-- > 0;)
					{
						VmfSolidSide side = solid.Sides[j];

						// detect excluded polygons.
						//if (IsExcludedMaterial(side.Material))
						//polygon.UserExcludeFromFinal = true;
						// detect collision-only brushes.
						//if (IsInvisibleMaterial(side.Material))
						//pr.IsVisible = false;

						// Only displacements blend a second layer; other faces get the material as vbsp patches it
						Material material = FaceMaterial(gameResources, role, side, brushFace: side.Displacement == null);
						// Decals can't go on a face a displacement replaces
						sideDrawn[j] = side.Displacement == null && FaceKind(gameResources, role, side) == VmfFaceKind.Drawn;

						// fallback to default material.
						if (material == null)
						{
							// Each warning logs a stack trace, which is costly with many missing materials
							//if (!side.Material.StartsWith("TOOLS"))
								Debug.LogWarning($"Could not find the Material {side.Material}");
							material = ChiselDefaultMaterials.Defaults.defaultFloorMaterial;
						}

						// create chisel surface for the clip.
						ChiselSurface surface = ChiselSurface.Create(material);

						// calculate the clipping planes.
						Plane clip = VmfPointsToUnityPlane(side.Plane);
						/*
						var normal = clip.normal;
						clip.distance += (normal.x * center.x) +
										 (normal.y * center.y) +
										 (normal.z * center.z);
						*/
						planes[j] = new float4(clip.normal, clip.distance);

						// check whether this surface is a displacement.
						if (side.Displacement != null)
						{
							//surface.DestinationFlags = SurfaceDestinationFlags.None;

							// keep track of the surface used to cut the mesh.
							DisplacementSurfaces.Add(new DisplacementSide { side = side, surface = surface, descriptionIndex = j });
							enabled = false;

							//surface = ChiselSurface.Create(ChiselDefaultMaterials.ForceShadowOnlySurfacesMaterial);
						}
						planeSurfaces[j] = surface;
					}


					// build a very large cube brush.
					ChiselBrushComponent go = CreateBrush(gameResources, brushModels, model, null, solid, role, roleName);

					// vbsp skips solids hidden in Hammer, so they are imported inactive
					if (solid.IsHidden) go.gameObject.SetActive(false);

					// TODO: should output all sides that are not displaced, but visible
					if (!enabled) go.enabled = false;

					// The brush is defined by its planes; the CSG derives the outline from them
					var pivot = PivotOf(solid);
					var localPlanes = GivePlanes(go, solid, pivot, planeSurfaces);

					for (int j = solid.Sides.Count; j-- > 0;)
					{
						VmfSolidSide side = solid.Sides[j];
						var surface = planeSurfaces[j];

						// calculate the texture coordinates against the local plane; displacements are built in world
						// space, against the world plane
						GetTextureSize(surface.RenderMaterial, out int w, out int h);
						if (side.Displacement != null)
							CalculateTextureCoordinates(go, unfixedOrigin, surface, new Plane(planes[j].xyz, planes[j].w), w, h, side.UAxis, side.VAxis, float3.zero);
						else
							CalculateTextureCoordinates(go, unfixedOrigin, surface, new Plane(localPlanes[j].xyz, localPlanes[j].w), w, h, side.UAxis, side.VAxis, pivot);
					}

					// null when the planes make no valid brush
					var outline = go.definition.Validate() ? go.definition.BrushOutline : null;

					BuildDisplacements(go, outline, planes, pivot, DisplacementSurfaces);

					go.transform.position += (Vector3)pivot;
					brushIndex.Add(solid, go, outline, sideDrawn);

                foreach (Transform child in go.transform)
                    child.position -= go.transform.position;

				}
				catch(Exception ex)
				{
					Debug.Log("brush failed");
					Debug.LogException(ex);
				}
			}

			var solidsLoopSeconds = importStopwatch.Elapsed.TotalSeconds;

            // iterate through all entities.
            for (int e = 0; e < world.Entities.Count; e++)
            {
#if UNITY_EDITOR
                ReportProgress("Chisel: Importing Source Engine Map (2/3)", "Converting Hammer Entities To Chisel Brushes", e, world.Entities.Count);
#endif
				try
				{
					VmfEntity entity = world.Entities[e];
					var isWater = string.Equals(entity.ClassName, "func_water_analog", StringComparison.OrdinalIgnoreCase);
					var waterMaterialName = isWater ? entity.GetText("WaterMaterial") : null;
					var waterMaterial = !string.IsNullOrEmpty(waterMaterialName)
						? gameResources.ImportVMT(waterMaterialName, brushFace: true)
						: null;

					// iterate through all entity solids.
					for (int i = 0; i < entity.Solids.Count; i++)
					{
						VmfSolid solid = entity.Solids[i];
						var waterSurfaceSide = isWater ? WaterSurfaceSideIndex(solid) : -1;
						var (role, roleName) = VmfBrushContents.RoleOf(entity.ClassName, VmfBrushContents.SideMaterialsOf(solid), gameResources.GetMaterialContents);

						var center = Vector3.zero;
						for (int j = 0; j < solid.Sides.Count; j++)
						{
							center.x += solid.Sides[j].Plane.P1.X;
							center.y += solid.Sides[j].Plane.P1.Y;
							center.z += solid.Sides[j].Plane.P1.Z;

							center.x += solid.Sides[j].Plane.P2.X;
							center.y += solid.Sides[j].Plane.P2.Y;
							center.z += solid.Sides[j].Plane.P2.Z;

							center.x += solid.Sides[j].Plane.P3.X;
							center.y += solid.Sides[j].Plane.P3.Y;
							center.z += solid.Sides[j].Plane.P3.Z;
						}
						center /= (float)(solid.Sides.Count * 3);

						var unfixedOrigin = center;
						center = Swizzle(center) * SourceEngineUnits.VmfInvMeters;

						// prepare for uv calculations of clip planes after cutting.
						var planes = new float4[solid.Sides.Count];
						var planeSurfaces = new ChiselSurface[solid.Sides.Count];
						var sideDrawn = new bool[solid.Sides.Count];
						// prepare for any displacements.
						DisplacementSurfaces.Clear();
						// clip all the sides out of the brush.
						for (int j = solid.Sides.Count; j-- > 0;)
						{
							VmfSolidSide side = solid.Sides[j];

							// detect excluded polygons.
							//if (IsExcludedMaterial(side.Material))
							//    polygon.UserExcludeFromFinal = true;
							// detect collision-only brushes.
							//if (IsInvisibleMaterial(side.Material))
							//    pr.IsVisible = false;

							Material material;
							if (isWater)
							{
								// Only the upper horizontal face of a func_water_analog gets its WaterMaterial;
								// the other faces only define the volume
								var isSurface = j == waterSurfaceSide;
								material = isSurface ? waterMaterial : ChiselDefaultMaterials.Defaults.userHiddenSurfacesMaterial;
								sideDrawn[j] = isSurface;
							} else
							{
								// As on world brushes. vbsp doesn't compile displacements on entity brushes
								// (DispGetFaceInfo), but they are imported as Hammer shows them.
								material = FaceMaterial(gameResources, role, side, brushFace: side.Displacement == null);
								sideDrawn[j] = side.Displacement == null && FaceKind(gameResources, role, side) == VmfFaceKind.Drawn;
							}

							// fallback to default material.
							if (material == null)
							{
								//if (!side.Material.StartsWith("TOOLS"))
									Debug.LogWarning($"Could not find the Material {side.Material}");
								material = ChiselDefaultMaterials.Defaults.defaultFloorMaterial;
							}

							// create chisel surface for the clip.
							ChiselSurface surface = ChiselSurface.Create(material);

							// calculate the clipping planes.
							Plane clip = VmfPointsToUnityPlane(side.Plane);
							/*
							var normal = clip.normal;
							clip.distance += (normal.x * center.x) +
											 (normal.y * center.y) +
											 (normal.z * center.z);
							*/
							planes[j] = new float4(clip.normal, clip.distance);
							planeSurfaces[j] = surface;

							// keep track of the surface used to cut the mesh
							if (!isWater && side.Displacement != null)
								DisplacementSurfaces.Add(new DisplacementSide { side = side, surface = surface, descriptionIndex = j });
						}

						ChiselBrushComponent go = CreateBrush(gameResources, brushModels, model, entity, solid, role, roleName);

						// vbsp skips hidden solids and entities, so they are imported inactive, per brush
						// since a shared func_detail model can't carry it per entity
						var hidden = solid.IsHidden || entity.IsHidden;
						if (hidden) go.gameObject.SetActive(false);

						// Displacement brushes are kept out of the CSG
						if (DisplacementSurfaces.Count > 0)
						{
							go.enabled = false;
							if (!hidden)
								Debug.LogWarning($"Source map import: displacement found on a(n) {entity.ClassName} entity (entity {entity.Id}, solid {solid.Id}), " +
												 "which vbsp does not compile; imported as Hammer shows it");
						}

						// The brush is defined by its planes
						var pivot = PivotOf(solid);
						var localPlanes = GivePlanes(go, solid, pivot, planeSurfaces);

					for (int j = solid.Sides.Count; j-- > 0;)
                    {
                        VmfSolidSide side = solid.Sides[j];
						var surface = planeSurfaces[j];

                        // calculate the texture coordinates against the local plane; displacements against the world plane
                        GetTextureSize(surface.RenderMaterial, out int w, out int h);
                        if (!isWater && side.Displacement != null)
                            CalculateTextureCoordinates(go, unfixedOrigin, surface, new Plane(planes[j].xyz, planes[j].w), w, h, side.UAxis, side.VAxis, float3.zero);
                        else
                            CalculateTextureCoordinates(go, center, surface, new Plane(localPlanes[j].xyz, localPlanes[j].w), w, h, side.UAxis, side.VAxis, pivot);
                    }

                    // null when the planes make no valid brush
                    var outline = go.definition.Validate() ? go.definition.BrushOutline : null;
                    BuildDisplacements(go, outline, planes, pivot, DisplacementSurfaces);
                    go.transform.position += (Vector3)pivot;
                    brushIndex.Add(solid, go, outline, sideDrawn);

                    // the displacements were built in world space and moved along with the brush
                    foreach (Transform child in go.transform)
                        child.position -= go.transform.position;

                    // detail brushes that do not affect the CSG world.
                    //if (entity.ClassName == "func_detail")
						//pr.IsNoCSG = true;
						// collision only brushes.
						//if (entity.ClassName == "func_vehicleclip")
						//pr.IsVisible = false;
					}
				}
				catch (Exception ex)
				{
					Debug.LogException(ex);
				}
			}

			var totalSeconds = importStopwatch.Elapsed.TotalSeconds;
			Debug.Log($"Source map import (world brushes): {totalSeconds:0.0}s total" +
					  ((world.Solids.Count > 0) ? $" ({solidsLoopSeconds * 1000.0 / world.Solids.Count:0.0} ms/solid)" : "") +
					  $" - {world.Solids.Count} solids, {world.Entities.Count} entity brushes, {s_TextureSizes.Count} materials");
		}

		// Builds the brush's displacements in world space, before the brush is moved to its pivot. The replaced faces
		// only cast shadows.
		static void BuildDisplacements(ChiselBrushComponent go, BrushMesh outline, float4[] planes, float3 pivot, List<DisplacementSide> displacements)
		{
			foreach (DisplacementSide displacement in displacements)
			{
				if (outline?.polygons == null)
					break;
				for (int polyidx = 0; polyidx < outline.polygons.Length; polyidx++)
				{
					var polygon = outline.polygons[polyidx];
					if (polygon.descriptionIndex != displacement.descriptionIndex)
						continue;

					Plane plane = new(planes[displacement.descriptionIndex].xyz, planes[displacement.descriptionIndex].w);
					List<Vector3> vertices = new();
					for (int e = polygon.firstEdge; e < polygon.firstEdge + polygon.edgeCount; e++)
						vertices.Add(outline.vertices[outline.halfEdges[e].vertexIndex] + pivot);

					BuildDisplacementSurface(go, displacement.side, displacement.surface, vertices, plane);
					go.surfaceArray.surfaces[displacement.descriptionIndex] = ChiselSurface.Create(ChiselDefaultMaterials.Defaults.forceShadowOnlySurfacesMaterial);
					break;
				}
			}
		}

		/// <summary>The upper horizontal face of a func_water_analog brush, drawn as its water surface.</summary>
		internal static int WaterSurfaceSideIndex(VmfSolid solid)
		{
			if (solid == null || solid.Sides == null)
				return -1;

			var best = -1;
			var bestHeight = float.NegativeInfinity;
			for (int i = 0; i < solid.Sides.Count; i++)
			{
				var plane = solid.Sides[i].Plane;
				var min = Mathf.Min(plane.P1.Z, Mathf.Min(plane.P2.Z, plane.P3.Z));
				var max = Mathf.Max(plane.P1.Z, Mathf.Max(plane.P2.Z, plane.P3.Z));
				if (max - min > 0.01f)
					continue;
				var height = (plane.P1.Z + plane.P2.Z + plane.P3.Z) / 3.0f;
				if (height <= bestHeight)
					continue;
				best = i;
				bestHeight = height;
			}
			return best;
		}

        // clip is the face's plane in texture space, and pivot is that space's origin in the world. Source projects
        // world positions, so the pivot is added to each axis's offset.
        private static void CalculateTextureCoordinates(ChiselBrushComponent pr, Vector3 unfixedOrigin, ChiselSurface surface, Plane clip, int textureWidth, int textureHeight, VmfAxis UAxis, VmfAxis VAxis, float3 pivot)
		{
			var localToPlaneSpace = MathExtensions.GenerateLocalToPlaneSpaceMatrix(new float4(clip.normal, clip.distance));
			var planeSpaceToLocal = math.inverse(localToPlaneSpace);

			var uscale =  1.0f / textureWidth;
			var vscale = -1.0f / textureHeight;

            var uVector = new float3(UAxis.Vector.X, UAxis.Vector.Y, UAxis.Vector.Z);
			var vVector = new float3(VAxis.Vector.X, VAxis.Vector.Y, VAxis.Vector.Z);

			uVector /= UAxis.Scale;
			vVector /= VAxis.Scale;

            var uoffset = UAxis.Translation;
            var voffset = VAxis.Translation;

			uVector = new float3(UAxis.Vector.X, UAxis.Vector.Y, UAxis.Vector.Z);
			vVector = new float3(VAxis.Vector.X, VAxis.Vector.Y, VAxis.Vector.Z);

			uVector = Swizzle(uVector);
			vVector = Swizzle(vVector);

			uVector /= UAxis.Scale;
			vVector /= VAxis.Scale;

			uVector /= SourceEngineUnits.VmfInvMeters;
			vVector /= SourceEngineUnits.VmfInvMeters;
			var umatrix = new double4(uVector, uoffset + math.dot((double3)uVector, (double3)pivot)) * uscale;
			var vmatrix = new double4(vVector, voffset + math.dot((double3)vVector, (double3)pivot)) * vscale;
		

			var matTex = Matrix4x4.identity;
			matTex.SetRow(0, (float4)umatrix);
			matTex.SetRow(1, (float4)vmatrix);
			matTex.SetRow(2, float4.zero);

			var uvMatrix = new UVMatrix(math.mul(matTex, planeSpaceToLocal));
			surface.surfaceDetails.UV0 = uvMatrix;
		}

		/// <summary>
		/// Determines whether the specified name is an excluded material.
		/// </summary>
		/// <param name="name">The name of the material.</param>
		/// <returns><c>true</c> if the specified name is an excluded material; otherwise, <c>false</c>.</returns>
		public static bool IsExcludedMaterial(string name)
        {
            switch (name.ToUpperInvariant().Replace('\\', '/'))
            {
                case "TOOLS/TOOLSNODRAW":
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Determines whether the specified name is an invisible material.
        /// </summary>
        /// <param name="name">The name of the material.</param>
        /// <returns><c>true</c> if the specified name is an invisible material; otherwise, <c>false</c>.</returns>
        public static bool IsInvisibleMaterial(string name)
        {
            switch (name.ToUpperInvariant().Replace('\\', '/'))
            {
                case "TOOLS/TOOLSCLIP":
                case "TOOLS/TOOLSNPCCLIP":
                case "TOOLS/TOOLSPLAYERCLIP":
                case "TOOLS/TOOLSGRENDADECLIP":
                case "TOOLS/TOOLSSTAIRS":
				case "TOOLS/TOOLS_XOGVOLUME":
					return true;
            }
            return false;
		}

		// What a face produces in Source, from its material
		static VmfFaceKind FaceKind(GameResources gameResources, VmfBrushRole role, VmfSolidSide side)
		{
			return VmfBrushContents.FaceKindOf(role, gameResources.GetMaterialContents(side.Material));
		}

		// The material for a face, by its kind (VmfBrushContents.FaceKindOf)
		static Material FaceMaterial(GameResources gameResources, VmfBrushRole role, VmfSolidSide side, bool brushFace)
		{
			var kind = FaceKind(gameResources, role, side);
			// find the material in the unity project automatically.
			if (ImportsItsMaterial(kind))
				return gameResources.ImportVMT(side.Material, brushFace: brushFace);
			switch (kind)
			{
				case VmfFaceKind.Sky:        return SkyFaceMaterial(RenderSettings.skybox);
				case VmfFaceKind.Collision:  return ChiselDefaultMaterials.Defaults.collisionSurfacesMaterial;
				case VmfFaceKind.ShadowOnly: return ChiselDefaultMaterials.Defaults.forceShadowOnlySurfacesMaterial;
				default:                     return ChiselDefaultMaterials.Defaults.userHiddenSurfacesMaterial;
			}
		}

		// Whether a face of this kind uses its own imported material rather than a built-in one
		static bool ImportsItsMaterial(VmfFaceKind kind)
		{
			return kind != VmfFaceKind.Sky && kind != VmfFaceKind.Collision && kind != VmfFaceKind.ShadowOnly && kind != VmfFaceKind.Hidden;
		}

		/// <summary>
		/// The materials <see cref="Import"/> will request for this world's brushes, in the same order, so they can be
		/// prepared together (GameResources.PrepareMaterials).
		/// </summary>
		public static List<(string material, bool isSprite, bool brushFace)> MaterialRequests(GameResources gameResources, VmfWorld world)
		{
			var requests = new List<(string material, bool isSprite, bool brushFace)>();
			foreach (var solid in world.Solids)
			{
				var (role, _) = VmfBrushContents.RoleOf(null, VmfBrushContents.SideMaterialsOf(solid), gameResources.GetMaterialContents);
				for (int j = solid.Sides.Count; j-- > 0;)
				{
					var side = solid.Sides[j];
					if (ImportsItsMaterial(FaceKind(gameResources, role, side)))
						requests.Add((side.Material, false, side.Displacement == null));
				}
			}
			foreach (var entity in world.Entities)
			{
				if (string.Equals(entity.ClassName, "func_water_analog", StringComparison.OrdinalIgnoreCase))
				{
					var waterMaterialName = entity.GetText("WaterMaterial");
					if (!string.IsNullOrEmpty(waterMaterialName))
						requests.Add((waterMaterialName, false, true));
					continue;
				}
				foreach (var solid in entity.Solids)
				{
					var (role, _) = VmfBrushContents.RoleOf(entity.ClassName, VmfBrushContents.SideMaterialsOf(solid), gameResources.GetMaterialContents);
					for (int j = solid.Sides.Count; j-- > 0;)
					{
						var side = solid.Sides[j];
						if (ImportsItsMaterial(FaceKind(gameResources, role, side)))
							requests.Add((side.Material, false, side.Displacement == null));
					}
				}
			}
			return requests;
		}

		/// <summary>
		/// The material for sky faces, which render and collide but cast no shadows, so they don't block light in a bake
		/// (<see cref="SurfaceDestinationFlagsExtensions.Normalize"/>). Existing surface metadata is kept.
		/// </summary>
		public static Material SkyFaceMaterial(Material skybox)
		{
			var material = MaterialImporter.SkyFaceMaterialOf(skybox);
			if (material == null || !UnityEditor.EditorUtility.IsPersistent(material) || material.HasMetadataOfType<ChiselSurfaceMetadata>())
				return material;

			var metadata = material.AddMetadataOfType<ChiselSurfaceMetadata>();
			if (metadata == null)
				return material;
			metadata.destinationFlags = SurfaceDestinationFlags.Renderable | SurfaceDestinationFlags.Collidable;
			UnityEditor.EditorUtility.SetDirty(metadata);
			UnityEditor.AssetDatabase.SaveAssetIfDirty(material);
			return material;
		}

		// World and entity brushes are named after their contents ("Glass 247412"); other brushes go to the model for
		// their role, named after it ("Clip 1234"), with default contents.
		static ChiselBrushComponent CreateBrush(GameResources gameResources, VmfBrushModels brushModels, ChiselModelComponent world,
												VmfEntity entity, VmfSolid solid, VmfBrushRole role, string roleName)
		{
			if (role != VmfBrushRole.World && role != VmfBrushRole.Entity)
			{
				var roleModel = brushModels.ModelFor(role, roleName, entity, solid);
				var roleBrush = ChiselComponentFactory.Create<ChiselBrushComponent>($"{roleName} {solid.Id}", roleModel);
				VmfBrushModels.SameStatic(roleModel.gameObject, roleBrush.gameObject);
				return roleBrush;
			}

			var model = (role == VmfBrushRole.World) ? world : brushModels.ModelFor(role, roleName, entity, solid);
			var (contents, contentsName) = VmfBrushContents.Of(solid, gameResources);
			var brush = ChiselComponentFactory.Create<ChiselBrushComponent>($"{contentsName} {solid.Id}", model);
			brush.Contents = contents;
			VmfBrushModels.SameStatic(model.gameObject, brush.gameObject);
			return brush;
		}

		/// <summary>
		/// A displacement vertex's colour: white, with the painted alpha (0..255) as the blend weight of the
		/// second layer. Unpainted displacements are 0, showing only the first layer.
		/// </summary>
		public static Color DisplacementVertexColor(VmfSolidSideDisplacement displacement, int row, int column)
		{
			var alphas = displacement.Alphas;
			var alpha = (row < alphas.Count && column < alphas[row].Count) ? alphas[row][column] : 0.0f;
			return new Color(1, 1, 1, Mathf.Clamp01(alpha / 255.0f));
		}

		private static void BuildDisplacementSurface(ChiselBrushComponent go, VmfSolidSide side, ChiselSurface surface, List<Vector3> vertices, Plane plane)
        {
            // create a new game object for the displacement.
            GameObject dgo = new GameObject("Displacement");
            dgo.transform.parent = go.transform;
            VmfBrushModels.SameStatic(go.gameObject, dgo);
            MeshRenderer meshRenderer = dgo.AddComponent<MeshRenderer>();
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.TwoSided;
			MeshFilter meshFilter = dgo.AddComponent<MeshFilter>();
            MeshCollider meshCollider = dgo.AddComponent<MeshCollider>();

			// create a mesh.
			Mesh mesh = new()
			{
				name = "Displacement"
			};

			var localToPlaneSpace = (Matrix4x4)MathExtensions.GenerateLocalToPlaneSpaceMatrix(new float4(plane.normal, plane.distance));
			var uvmatrix = surface.surfaceDetails.UV0.ToMatrix4x4();
			uvmatrix *= localToPlaneSpace;

            var vmfStartPosition = Swizzle(side.Displacement.StartPosition) * SourceEngineUnits.VmfInvMeters;

			int[] vertex_winding_indices = new int[4];
			vertex_winding_indices[0] = 0;
			vertex_winding_indices[1] = 1;
			vertex_winding_indices[2] = 2;
			vertex_winding_indices[3] = 3;

			for (int ff = 0; ff < vertices.Count; ff++)
			{
				float diff1 = math.abs(vertices[ff].x - vmfStartPosition.x);
				float diff2 = math.abs(vertices[ff].y - vmfStartPosition.y);
				float diff3 = math.abs(vertices[ff].z - vmfStartPosition.z);

				if ((diff1 < 0.001f) && (diff2 < 0.001f) && (diff3 < 0.001f))
				{
					vertex_winding_indices[0] = (ff    );
					vertex_winding_indices[1] = (ff + 1) % 4;
					vertex_winding_indices[2] = (ff + 2) % 4;
					vertex_winding_indices[3] = (ff + 3) % 4;
					break;
				}
			}

			int power = (int)math.pow(2, (int)side.Displacement.Power) + 1;
			float step = 1.0f / (power - 1);

            var vertex0 = vertices[vertex_winding_indices[0]];
			var vertex1 = vertices[vertex_winding_indices[1]];
			var vertex2 = vertices[vertex_winding_indices[2]];
			var vertex3 = vertices[vertex_winding_indices[3]];

			var eastAxis  = (vertex2 - vertex3) * step;
			var westAxis  = (vertex1 - vertex0) * step;

			var meshVertices = new Vector3[power * power];
			var meshUVs = new Vector2[power * power];
			var meshColors = new Color[power * power];

			var faceNormal = -plane.normal;
			for (int v = 0, x = 0; x < power ; x++)
			{
				var normals = side.Displacement.Normals[x];
				var offsets = side.Displacement.Offsets[x];
				var distances = side.Displacement.Distances[x];

				var eastVector = vertex3 + (eastAxis * x);
				var westVector = vertex0 + (westAxis * x);

				var axis = (eastVector - westVector) * step;
				for (int z = 0; z < power; z++, v++)
				{
					var vertex = (axis * (float)z) + westVector;
					var result = (faceNormal * side.Displacement.Elevation);
					var normal = Swizzle(normals[z]);
					var offset = Swizzle(offsets[z]);
					var distance = distances[z];
					meshVertices[v] = vertex + ((result + (normal * distance)) * SourceEngineUnits.VmfInvMeters) + (offset * SourceEngineUnits.VmfInvMeters);
					meshUVs[v] = uvmatrix.MultiplyPoint(vertex);
					meshColors[v] = DisplacementVertexColor(side.Displacement, x, z);
				}
			}

			int quadCount = ( power - 1 ) * ( power - 1);
            var meshTriangles = new int[quadCount * 6];
            for (int polystart = 0, t = 0, x = 0; x < (power-1); x++, polystart++)
            {
                for (int z = 0; z < (power-1); z++, polystart++, t += 6)
                {
                    var quadIndex0 = polystart;
                    var quadIndex1 = polystart + 1;
                    var quadIndex2 = polystart + power + 1;
                    var quadIndex3 = polystart + power;

                    meshTriangles[t + 0] = quadIndex0;
                    meshTriangles[t + 1] = quadIndex2;
                    meshTriangles[t + 2] = quadIndex1;

                    meshTriangles[t + 3] = quadIndex0;
                    meshTriangles[t + 4] = quadIndex3;
                    meshTriangles[t + 5] = quadIndex2;
				}
            }

			mesh.SetVertices(meshVertices);
            mesh.SetUVs(0, meshUVs);
            mesh.SetColors(meshColors);
            mesh.SetTriangles(meshTriangles, 0);

            // center the mesh.
            {
                mesh.RecalculateBounds();
                Vector3 meshCenter = mesh.bounds.center;
                for (int i = 0; i < meshVertices.Length; i++)
                {
                    meshVertices[i] -= meshCenter;
                }
                mesh.SetVertices(meshVertices);
                mesh.RecalculateBounds();
                dgo.transform.position = meshCenter;
            }

            mesh.RecalculateNormals();
            mesh.RecalculateTangents();

            meshFilter.sharedMesh = mesh;
            meshCollider.sharedMesh = mesh;
            meshRenderer.sharedMaterial = surface.RenderMaterial;
        }
    }
}
