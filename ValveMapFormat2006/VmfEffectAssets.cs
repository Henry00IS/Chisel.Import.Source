using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Chisel.Import.Source.VPKTools;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// The material and mesh assets the importer makes for effects (glows, spotlight beams, tinted sprites, lens
	/// flares), shared by every map that uses them:
	/// <list type="bullet">
	/// <item>a base material per effect texture and shader, next to the game's material;</item>
	/// <item>a Material Variant per differing setting (a tint, a fade distance), next to its parent;</item>
	/// <item>meshes under effects/ in the import folder.</item>
	/// </list>
	/// </summary>
	/// <remarks>
	/// They carry a version stamp (<see cref="GeneratedAssetVersion"/>). Outdated assets are rebuilt in place, so
	/// their GUIDs are kept.
	/// </remarks>
	internal static class VmfEffectAssets
	{
		/// <summary>Bump when what these assets are built with changes.</summary>
		public static readonly (string generator, int version) GeneratedVersion = ("effect-asset", 2);

		/// <summary>
		/// The base material that draws an effect's texture with the shader:
		/// "materials/&lt;material&gt; (&lt;purpose&gt;).mat" in the import folder.
		/// </summary>
		public static Material GetBaseMaterial(string materialName, Texture2D texture, Shader shader, string purpose)
		{
			if (string.IsNullOrEmpty(materialName) || texture == null || shader == null)
				return null;

			// Normalized as in the game's file system, which the imported materials follow
			var name = materialName.Replace('\\', '/').ToLowerInvariant();
			if (name.StartsWith("materials/"))
				name = name.Substring("materials/".Length);
			if (name.EndsWith(".vmt"))
				name = name.Substring(0, name.Length - ".vmt".Length);

			var fullName = $"materials/{name} ({purpose}).mat";
			return GetOrBuild(PackagePath.GetAssetPath(fullName).Replace('\\', '/'),
							  () => new Material(shader) { mainTexture = texture },
							  existing => existing.shader == shader && existing.mainTexture == texture,
							  destinationPath: PackagePath.GetOutputPath(fullName));
		}

		/// <summary>
		/// A Material Variant of the parent: "&lt;parent&gt; &lt;key&gt;.mat" next to the parent. The key names the
		/// settings that <paramref name="configure"/> sets as overrides.
		/// </summary>
		public static Material GetMaterialVariant(Material parent, string key, Action<Material> configure)
		{
			if (parent == null)
				return null;

			var parentPath = AssetDatabase.GetAssetPath(parent);
			if (string.IsNullOrEmpty(parentPath))
			{
				Debug.LogError($"The material {parent.name} is not an asset, so it can't have variants");
				return null;
			}

			return GetOrBuild(SiblingPath(parentPath, $"{parent.name} {key}", ".mat"), () =>
			{
				var variant = new Material(parent) { parent = parent };
				configure(variant);
				return variant;
			}, existing => existing.parent == parent && CarriesSettings(existing, parent, configure),
			// CopySerialized doesn't carry the overrides, so they are set again
			configure, together: true);
		}

		/// <summary>
		/// Whether all of the variant's shader values match what <paramref name="configure"/> gives a copy of its
		/// parent. Compares against a fresh copy of the parent, because copying a variant saved with another shader
		/// logs an error per property.
		/// </summary>
		static bool CarriesSettings(Material variant, Material parent, Action<Material> configure)
		{
			if (variant.shader != parent.shader)
				return false;
			var probe = new Material(parent);
			try
			{
				configure(probe);
				var shader = parent.shader;
				for (int i = 0; i < shader.GetPropertyCount(); i++)
				{
					var id = shader.GetPropertyNameId(i);
					var same = shader.GetPropertyType(i) switch
					{
						UnityEngine.Rendering.ShaderPropertyType.Color   => probe.GetColor(id) == variant.GetColor(id),
						UnityEngine.Rendering.ShaderPropertyType.Vector  => probe.GetVector(id) == variant.GetVector(id),
						UnityEngine.Rendering.ShaderPropertyType.Texture => probe.GetTexture(id) == variant.GetTexture(id),
						UnityEngine.Rendering.ShaderPropertyType.Int     => probe.GetInteger(id) == variant.GetInteger(id),
						_                                                => probe.GetFloat(id) == variant.GetFloat(id)
					};
					if (!same)
						return false;
				}
				return true;
			}
			finally
			{
				UnityEngine.Object.DestroyImmediate(probe);
			}
		}

		/// <summary>
		/// An asset name derived from <paramref name="key"/>, which describes everything the asset is made from:
		/// the first 16 hex digits of its SHA-1.
		/// </summary>
		public static string ContentName(string key)
		{
			using var sha = System.Security.Cryptography.SHA1.Create();
			return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key)))
							   .Replace("-", "").Substring(0, 16).ToLowerInvariant();
		}

		/// <summary>A mesh at effects/&lt;name&gt;.asset in the import folder.</summary>
		public static Mesh GetMesh(string name, Func<Mesh> build)
		{
			var fullName = $"effects/{name}.asset";
			return GetOrBuild(PackagePath.GetAssetPath(fullName).Replace('\\', '/'), build, existing => true, destinationPath: PackagePath.GetOutputPath(fullName),
							  together: true);
		}

		// New meshes and Material Variants waiting for the open batch to end (Together)
		static Dictionary<string, UnityEngine.Object> s_Unwritten;
		static List<(UnityEngine.Object asset, string assetPath)> s_UnwrittenInOrder;

		/// <summary>
		/// Opens a batch that ends when disposed. New meshes and Material Variants are returned at once but written
		/// together when the batch ends, with a single asset refresh. Base materials are written immediately, since a
		/// variant's parent must be an asset.
		/// </summary>
		public static Batch Together()
		{
			if (s_Unwritten != null)
				return new Batch(false);
			s_Unwritten = new Dictionary<string, UnityEngine.Object>();
			s_UnwrittenInOrder = new List<(UnityEngine.Object asset, string assetPath)>();
			return new Batch(true);
		}

		/// <summary>See <see cref="Together"/>. Disposing twice, or disposing a nested batch, does nothing.</summary>
		public sealed class Batch : IDisposable
		{
			bool open;

			internal Batch(bool open) => this.open = open;

			public void Dispose()
			{
				if (!open)
					return;
				open = false;
				var unwritten = s_UnwrittenInOrder;
				s_Unwritten = null;
				s_UnwrittenInOrder = null;
				foreach (var (_, assetPath) in unwritten)
					PackagePath.EnsureDirectoriesExist(Path.GetFullPath(assetPath));
				UnityAssets.CreateStampedTogether(unwritten, GeneratedVersion);
			}
		}

		static string SiblingPath(string assetPath, string name, string extension)
		{
			foreach (var invalid in Path.GetInvalidFileNameChars())
				name = name.Replace(invalid, '_');
			return Path.Combine(Path.GetDirectoryName(assetPath), name + extension).Replace('\\', '/');
		}

		/// <summary>
		/// The asset at the path, built when it is missing, doesn't match, or is older than <see cref="GeneratedVersion"/>.
		/// An existing one is rebuilt in place to keep its GUID, then <paramref name="reapply"/> runs on it. With
		/// <paramref name="together"/>, a new asset is written when the open batch ends (<see cref="Together"/>).
		/// </summary>
		static T GetOrBuild<T>(string assetPath, Func<T> build, Func<T, bool> matches, Action<T> reapply = null, string destinationPath = null,
							   bool together = false)
			where T : UnityEngine.Object
		{
			if (s_Unwritten != null && s_Unwritten.TryGetValue(assetPath, out var unwritten))
				return (T)unwritten;

			var existing = AssetDatabase.LoadAssetAtPath<T>(assetPath);
			if (existing != null && matches(existing) && GeneratedAssetVersion.IsCurrent(assetPath, GeneratedVersion))
				return existing;

			var built = build();
			built.name = Path.GetFileNameWithoutExtension(assetPath);
			if (existing != null)
			{
				EditorUtility.CopySerialized(built, existing);
				existing.name = built.name;
				reapply?.Invoke(existing);
				UnityEngine.Object.DestroyImmediate(built);
				UnityAssets.SaveStamped(existing, GeneratedVersion);
			}
			else if (together && s_Unwritten != null)
			{
				s_Unwritten.Add(assetPath, built);
				s_UnwrittenInOrder.Add((built, assetPath));
				existing = built;
			}
			else
			{
				PackagePath.EnsureDirectoriesExist(destinationPath ?? Path.GetFullPath(assetPath));
				UnityAssets.CreateStamped(built, assetPath, GeneratedVersion);
				existing = built;
			}
			return existing;
		}
	}
}
