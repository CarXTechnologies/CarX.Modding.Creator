using System.Reflection;
using Modio.Mods;

namespace CarX.Modding.Creator.Publishing.ModIo
{
	/// <summary>Address of a mod's page on mod.io, as mod.io itself reports it.</summary>
	/// <remarks>
	/// It cannot be built from the id: the site finds a page only by the mod's short name (name_id), which mod.io derives
	/// from the title and the author can change. The plugin keeps the address but closes it (Mod.LastModObject and
	/// ModObject.ProfileUrl are internal up to v2026.7 and public in v2026.12), so reflection reads it from either version.
	/// </remarks>
	internal static class ModIoPageUrl
	{
		private const BindingFlags AnyInstanceMember = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		private static readonly PropertyInfo s_modObject = typeof(Mod).GetProperty("LastModObject", AnyInstanceMember);

		private static readonly FieldInfo s_profileUrl = s_modObject?.PropertyType.GetField("ProfileUrl", AnyInstanceMember);

		/// <summary>Empty while the mod has not been read from mod.io yet, or if the plugin no longer has these members.</summary>
		public static string Get(Mod mod)
		{
			return s_profileUrl?.GetValue(s_modObject.GetValue(mod)) as string ?? string.Empty;
		}
	}
}
