namespace FluentValidation.Resources;

internal static class MessageOverrides {
	public static void Set(string path, string culture, string key, string message) {
		using var writer = new StreamWriter(path, append: true);
		writer.Write(culture + "\t" + key + "\t" + message + "\n");
	}

	public static string? Find(string path, string culture, string key) {
		if (!File.Exists(path)) {
			return null;
		}
		string? found = null;
		using var reader = new StreamReader(path);
		string? line = reader.ReadLine();
		while (line != null) {
			if (CultureOf(line) == culture && KeyOf(line) == key) {
				found = MessageOf(line);
			}
			line = reader.ReadLine();
		}
		return found;
	}

	public static void Remove(string path, string culture, string key) {
		if (!File.Exists(path)) {
			return;
		}
		var kept = new List<string>();
		using (var reader = new StreamReader(path)) {
			string? line = reader.ReadLine();
			while (line != null) {
				if (!(CultureOf(line) == culture && KeyOf(line) == key)) {
					kept.Add(line);
				}
				line = reader.ReadLine();
			}
		}
		using var writer = new StreamWriter(path, append: false);
		foreach (var line in kept) {
			writer.Write(line + "\n");
		}
	}

	public static int Count(string path, string culture) {
		if (!File.Exists(path)) {
			return 0;
		}
		var keys = new List<string>();
		using var reader = new StreamReader(path);
		string? line = reader.ReadLine();
		while (line != null) {
			if (CultureOf(line) == culture && !keys.Contains(KeyOf(line))) {
				keys.Add(KeyOf(line));
			}
			line = reader.ReadLine();
		}
		return keys.Count;
	}

	private static string CultureOf(string line) {
		int first = line.IndexOf('\t');
		return first < 0 ? line : line.Substring(0, first);
	}

	private static string KeyOf(string line) {
		int first = line.IndexOf('\t');
		int second = line.IndexOf('\t', first + 1);
		return second < 0 ? "" : line.Substring(first + 1, second - first - 1);
	}

	private static string MessageOf(string line) {
		int first = line.IndexOf('\t');
		int second = line.IndexOf('\t', first + 1);
		return second < 0 ? "" : line.Substring(second + 1);
	}
}
