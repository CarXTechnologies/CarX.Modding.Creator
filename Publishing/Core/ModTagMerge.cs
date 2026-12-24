using System;
using System.Collections.Generic;

namespace CarX.Modding.Creator.Publishing
{
	/// <summary>Decides which tags to add to an entry that already has some.</summary>
	public static class ModTagMerge
	{
		/// <summary>
		/// Adds the <paramref name="required"/> tags the entry lacks and keeps every tag it has.
		/// </summary>
		/// <param name="current">Tags the entry has now, including the ones its author picked on the vendor site.</param>
		/// <param name="singleChoiceGroups">
		/// Tag groups an entry can have only one tag of. A required tag is skipped when the entry already has another tag of
		/// its group: the author's choice wins, and the vendor would reject two.
		/// </param>
		/// <returns>The full new tag list, or null when there is nothing to add and the tags must not be sent.</returns>
		public static string[] AddMissing(
			IReadOnlyCollection<string> current,
			IReadOnlyCollection<string> required,
			IReadOnlyCollection<IReadOnlyCollection<string>> singleChoiceGroups)
		{
			var result = new List<string>(current ?? Array.Empty<string>());
			int originalCount = result.Count;

			foreach (string tag in required ?? Array.Empty<string>())
			{
				if (!string.IsNullOrWhiteSpace(tag) && !Contains(result, tag) && !IsGroupTaken(result, tag, singleChoiceGroups))
				{
					result.Add(tag);
				}
			}

			return result.Count > originalCount ? result.ToArray() : null;
		}

		private static bool IsGroupTaken(
			IReadOnlyCollection<string> tags,
			string tag,
			IReadOnlyCollection<IReadOnlyCollection<string>> singleChoiceGroups)
		{
			foreach (IReadOnlyCollection<string> group in singleChoiceGroups ?? Array.Empty<IReadOnlyCollection<string>>())
			{
				if (!Contains(group, tag))
				{
					continue;
				}

				foreach (string existing in tags)
				{
					if (Contains(group, existing))
					{
						return true;
					}
				}
			}

			return false;
		}

		private static bool Contains(IReadOnlyCollection<string> tags, string tag)
		{
			foreach (string value in tags)
			{
				if (string.Equals(value, tag, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}
	}
}
