using System;
using System.Collections.Generic;
using Chisel.Components;
using UnityEngine;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
    /// <summary>
    /// The models for brushes that aren't world geometry, created on demand next to the world model:
    /// <list type="bullet">
    /// <item>"Clips": a collider-only model per kind of clip.</item>
    /// <item>"Triggers": an object per trigger entity, with a convex trigger collider model per brush.</item>
    /// <item>"Tool Brushes": shadow-only light blockers, and models that make nothing (hints, origins, vis and
    /// effect entities).</item>
    /// <item>"Brush Entities": a model per brush entity (func_brush, func_door...), rendering and colliding as the
    /// entity does at map start (<see cref="VmfBrushContents.EntityState"/>).</item>
    /// </list>
    /// Everything sits at the root's origin, like the world model.
    /// </summary>
    public sealed class VmfBrushModels
    {
        const string kClipsGroup    = "Clips";
        const string kTriggersGroup = "Triggers";
        const string kToolsGroup    = "Tool Brushes";

        // The clips' layers (VmfCollisionLayers)
        static readonly IReadOnlyDictionary<string, string> kClipLayers = VmfCollisionLayers.ClipLayersByModelName;

        readonly Transform root;
        readonly Dictionary<string, Transform> groups = new();
        readonly Dictionary<string, ChiselModelComponent> models = new();
        readonly Dictionary<VmfEntity, Transform> entities = new();

        public VmfBrushModels(Transform root)
        {
            this.root = root;
        }

        // Brush entity classes that move
        static readonly HashSet<string> kMovingClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "func_door", "func_door_rotating", "func_water_analog", "func_movelinear", "func_rotating", "func_platrot",
            "func_plat", "func_train", "func_tracktrain", "func_tanktrain", "func_trackchange", "func_trackautochange",
            "func_button", "func_rot_button", "momentary_rot_button", "func_pushable", "func_guntarget",
            "func_tank", "func_tankairboatgun", "func_tankapcrocket", "func_tanklaser", "func_tankmortar",
            "func_tankphyscannister", "func_tankpulselaser", "func_tankrocket", "func_tank_combine_cannon",
            "func_tank_gatling",
        };

        /// <summary>
        /// Whether a brush entity can move: its class moves, or it has a parent. A world brush (null) can't.
        /// </summary>
        public static bool CanMove(VmfEntity entity)
        {
            return entity != null &&
                   (!string.IsNullOrEmpty(entity.GetText("parentname")) ||
                    kMovingClasses.Contains(entity.ClassName) ||
                    VmfCollisionLayers.MoverLayerOf(null, entity.ClassName) != null);
        }

#if UNITY_EDITOR
        // ContributeGI is set separately (VmfProbeVolumes.MarkModelInTheBakedLighting); from 6000.7 occlusion is
        // culled on the GPU, without occluder flags
        const UnityEditor.StaticEditorFlags kStatic = UnityEditor.StaticEditorFlags.BatchingStatic |
#if !UNITY_6000_7_OR_NEWER
                                                      UnityEditor.StaticEditorFlags.OccludeeStatic |
                                                      UnityEditor.StaticEditorFlags.OccluderStatic |
#endif
                                                      UnityEditor.StaticEditorFlags.ReflectionProbeStatic;
#endif

        /// <summary>
        /// Makes an imported object static when it can't move. Objects that can move are only reflection probe
        /// static, as Source's cubemaps see them at their start position.
        /// </summary>
        public static void SetStatic(GameObject gameObject, bool moves)
        {
#if UNITY_EDITOR
            var flags = moves ? UnityEditor.StaticEditorFlags.ReflectionProbeStatic
                              : UnityEditor.GameObjectUtility.GetStaticEditorFlags(gameObject) | kStatic;
            UnityEditor.GameObjectUtility.SetStaticEditorFlags(gameObject, flags);
#endif
        }

        /// <summary>Copies the static flags from a model to a brush, or from a brush to a displacement</summary>
        public static void SameStatic(GameObject from, GameObject to)
        {
#if UNITY_EDITOR
            UnityEditor.GameObjectUtility.SetStaticEditorFlags(to, UnityEditor.GameObjectUtility.GetStaticEditorFlags(from));
#endif
        }

        /// <summary>The model a brush with this role goes to. <paramref name="entity"/> is null for a world brush.</summary>
        public ChiselModelComponent ModelFor(VmfBrushRole role, string name, VmfEntity entity, VmfSolid solid)
        {
            switch (role)
            {
                case VmfBrushRole.Trigger:
                {
                    var model = CreateModel($"{name} {solid.Id}", EntityObject(kTriggersGroup, entity), render: false, collide: true);
                    SetStatic(model.gameObject, CanMove(entity));
                    model.colliderSettings.isTrigger = true;
                    model.colliderSettings.convex    = true;
                    return model;
                }
                case VmfBrushRole.Collider:
                    return SharedModel(kClipsGroup, name, render: false, collide: true);
                case VmfBrushRole.ShadowCaster:
                    return SharedModel(kToolsGroup, name, render: true, collide: false);
                case VmfBrushRole.Entity:
                {
                    // All func_detail brushes share one model, so they don't carve into the world model
                    if (string.Equals(entity?.ClassName, "func_detail", System.StringComparison.OrdinalIgnoreCase))
                        return SharedModel("Brush Entities", "Details", render: true, collide: true);

                    var state = VmfBrushContents.EntityState(entity);
                    var model = SharedModel("Brush Entities", EntityName(entity), state.render, state.collide, !state.active, CanMove(entity));
                    (model.renderSettings.castShadows, model.renderSettings.receiveShadows) = VmfBrushContents.EntityShadows(entity);
                    // func_physbox goes on the physics layer, so physics clips block it
                    VmfCollisionLayers.PlaceOnMoverLayer(model.gameObject, null, entity.ClassName);
                    return model;
                }
                default:
                    // A helper entity's brushes share a model named after the entity
                    if (entity != null && name == entity.ClassName)
                        return SharedModel(kToolsGroup, EntityName(entity), render: false, collide: false, entity.IsHidden, CanMove(entity));
                    return SharedModel(kToolsGroup, name, render: false, collide: false);
            }
        }

        static string EntityName(VmfEntity entity)
        {
            var name = $"{entity.ClassName} {entity.Id}";
            var targetName = entity.GetText("targetname");
            return string.IsNullOrEmpty(targetName) ? name : $"{name} {targetName}";
        }

        ChiselModelComponent SharedModel(string group, string name, bool render, bool collide, bool hidden = false, bool moves = false)
        {
            var key = group + "/" + name;
            if (models.TryGetValue(key, out var model) && model != null)
                return model;

            model = CreateModel(name, Group(group), render, collide);
            SetStatic(model.gameObject, moves);
#if UNITY_EDITOR
            // Static rendered brushes are baked, as VRAD lights them; moving ones are lit by probes
            if (render && !moves)
                VmfProbeVolumes.MarkModelInTheBakedLighting(model.gameObject);
#endif
			if (kClipLayers.TryGetValue(name, out var layerName) && layerName != null)
            {
                var layer = LayerMask.NameToLayer(layerName);
                if (layer >= 0)
                    model.gameObject.layer = layer;
            }
            if (hidden)
                model.gameObject.SetActive(false);
            models[key] = model;
            return model;
        }

        Transform EntityObject(string group, VmfEntity entity)
        {
            if (entities.TryGetValue(entity, out var entityObject) && entityObject != null)
                return entityObject;

            entityObject = new GameObject(EntityName(entity)).transform;
            entityObject.SetParent(Group(group), false);
            // vbsp skips hidden entities
            if (entity.IsHidden)
                entityObject.gameObject.SetActive(false);
            entities[entity] = entityObject;
            return entityObject;
        }

        Transform Group(string name)
        {
            if (groups.TryGetValue(name, out var group) && group != null)
                return group;

            group = new GameObject(name).transform;
            group.SetParent(root, false);
            groups[name] = group;
            return group;
        }

        static ChiselModelComponent CreateModel(string name, Transform parent, bool render, bool collide)
        {
            var model = ChiselComponentFactory.Create<ChiselModelComponent>(name, parent);
            model.CreateRenderComponents   = render;
            model.CreateColliderComponents = collide;
			if (model.colliderSettings == null)
            {
                model.colliderSettings = new ChiselGeneratedColliderSettings();
                model.colliderSettings.Reset();
            }
            if (model.renderSettings == null)
            {
                model.renderSettings = new ChiselGeneratedRenderSettings();
                model.renderSettings.Reset();
            }
            return model;
        }
    }
}
