// Directives.cs - the libraries that object files ask the linker for.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

static class Directives
{
	static readonly Regex DefaultLib = new Regex("[/-]DEFAULTLIB:(\"[^\"]+\"|\\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	static readonly Regex Named = new Regex("\x04([^\\x00-\\x1f<>|*?\"\x7f]{1,259})\\x00", RegexOptions.CultureInvariant);

	// From an object, or from every object of a library.
	public static IEnumerable<string> Libraries(string Name)
	{
		var Found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		try
		{
			using (var S = new BufferedStream(new FileStream(Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), 4096))
			{
				byte[] Start = Bytes(S, 0, 8);
				// Made by clang for optimizing at link time. The options for the linker are in there as text.
				if (Start[0] == 'B' && Start[1] == 'C' && Start[2] == 0xC0 && Start[3] == 0xDE)
				{
					if (S.Length < 1 << 28)
						foreach (Match M in DefaultLib.Matches(Encoding.GetEncoding(28591).GetString(Bytes(S, 0, (int)S.Length))))
							Found.Add(M.Groups[1].Value.Trim('"').Split('\0')[0]);
				}
				else if (Encoding.ASCII.GetString(Start) != "!<arch>\n")
					FromObject(S, 0, S.Length, Found);
				else
					for (long At = 8; At + 60 <= S.Length;)
					{
						string Head = Encoding.ASCII.GetString(Bytes(S, At, 60));
						long Size;
						if (!long.TryParse(Head.Substring(48, 10).Trim(), out Size)) break;
						// Those that start with a slash and no number are lists for the linker.
						if (Head[0] != '/' || char.IsDigit(Head[1])) FromObject(S, At + 60, Size, Found);
						At += 60 + Size + (Size & 1);
					}
			}
		}
		catch (Exception E) when (E is IOException || E is UnauthorizedAccessException) { }
		return Found.Select(l => Path.HasExtension(l) ? l : l + ".lib");
	}

	static byte[] Bytes(Stream S, long At, int Count)
	{
		var B = new byte[Count];
		S.Position = At;
		int Got = 0, N;
		while (Got < Count && (N = S.Read(B, Got, Count - Got)) > 0) Got += N;
		return B;
	}

	static void FromObject(Stream S, long At, long Size, HashSet<string> Found)
	{
		if (Size < 60) return;
		byte[] Head = Bytes(S, At, 60);
		long Sections = BitConverter.ToUInt16(Head, 2), Table = 20 + BitConverter.ToUInt16(Head, 16);
		if (BitConverter.ToUInt16(Head, 0) == 0 && Sections == 0xFFFF) // Not a plain object.
		{
			if (BitConverter.ToUInt16(Head, 4) == 1 && BitConverter.ToUInt32(Head, 12) == 0x0CB3FE38) // Made with /GL.
			{
				FromObject(S, At + 32, Size - 32, Found);
				return;
			}
			if (BitConverter.ToUInt16(Head, 4) < 2) return; // An import.
			Sections = BitConverter.ToUInt32(Head, 44); // Made with /bigobj.
			Table = 56;
		}
		if (Sections == 0 || Table + Sections * 40 > Size) return;
		byte[] All = Bytes(S, At + Table, (int)Sections * 40);
		for (int I = 0; I < All.Length; I += 40)
		{
			string Section = Encoding.ASCII.GetString(All, I, 8);
			if (Section != ".drectve" && Section != ".cil$gl\0") continue;
			long Length = BitConverter.ToUInt32(All, I + 16), Data = BitConverter.ToUInt32(All, I + 20);
			if (Length > (Section[1] == 'c' ? 1 << 28 : 1 << 20) || Data + Length > Size) continue;
			if (Section[1] == 'c')
			{
				// Nobody says what the compiler writes here for the linker's compiler. #pragma comment(lib) is a 4 and the name. Something
				// else that looks the same does no harm: only names of libraries that exist count.
				foreach (Match M in Named.Matches(Encoding.GetEncoding(28591).GetString(Bytes(S, At + Data, (int)Length))))
					Found.Add(M.Groups[1].Value);
				continue;
			}
			foreach (Match M in DefaultLib.Matches(Encoding.UTF8.GetString(Bytes(S, At + Data, (int)Length))))
				Found.Add(M.Groups[1].Value.Trim('"'));
		}
	}
}
