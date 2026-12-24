# Compares MSBuild's tracking files of two builds of the same solution: what each tool read and wrote. A file MSBuild knows of after
# a build of its own, but not after one with msfastbuild, is a file that could change without anything being built again.
# tlogs.ps1 -Want DIR -Have DIR [-Most N]
param([Parameter(Mandatory)][string]$Want, [Parameter(Mandatory)][string]$Have, [int]$Most = 15)
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
public static class Tlogs {
    static readonly StringComparer NoCase = StringComparer.OrdinalIgnoreCase;
    // "read cl DIRECTORY SOURCE" -> files
    public static Dictionary<string, HashSet<string>> Load(string Top) {
        var All = new Dictionary<string, HashSet<string>>(NoCase);
        foreach (string Log in Directory.EnumerateFiles(Top, "*.tlog", SearchOption.AllDirectories)) {
            string Name = Path.GetFileName(Log).ToLowerInvariant();
            string Kind = Name.Contains(".read.") ? "read" : Name.Contains(".write.") ? "write" : null;
            if (Kind == null) continue;
            string Tool = new string(Name.TakeWhile(char.IsLetter).ToArray());
            string Key = Kind + " " + Tool + " " + Path.GetDirectoryName(Log).Substring(Top.Length).TrimStart('\\') + " ";
            var Now = new List<HashSet<string>>();
            foreach (string L in File.ReadLines(Log)) {
                if (L.Length == 0 || L[0] == '#') continue;
                if (L[0] == '^') {
                    Now.Clear();
                    // The compiler has an entry for each source; for the others the order of the inputs says nothing.
                    string[] Roots = L.Substring(1).Split('|');
                    if (Tool != "cl") Roots = new[] { string.Join("|", Roots.OrderBy(r => r, NoCase)) };
                    foreach (string R in Roots) {
                        HashSet<string> S;
                        if (!All.TryGetValue(Key + R, out S)) All[Key + R] = S = new HashSet<string>(NoCase);
                        Now.Add(S);
                    }
                } else foreach (var S in Now) S.Add(L);
            }
        }
        return All;
    }
    static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows), Temp = Path.GetFullPath(Path.GetTempPath());
    static bool Counts(string F) {
        return !F.StartsWith(Windows, StringComparison.OrdinalIgnoreCase) && !F.StartsWith(Temp, StringComparison.OrdinalIgnoreCase);
    }
    public static string[] Missing(Dictionary<string, HashSet<string>> Want, Dictionary<string, HashSet<string>> Have) {
        var R = new List<string>();
        foreach (var W in Want) {
            HashSet<string> H;
            if (!Have.TryGetValue(W.Key, out H)) { R.Add("entry\t" + W.Key + "\t" + W.Value.Count); continue; }
            foreach (string F in W.Value) if (!H.Contains(F) && Counts(F)) R.Add("file\t" + W.Key + "\t" + F);
        }
        return R.ToArray();
    }
}
'@
$want_ = [Tlogs]::Load((Resolve-Path $Want).Path); $have_ = [Tlogs]::Load((Resolve-Path $Have).Path)
function Report($title, $lines) {
    "== ${title}: $($lines.Count)"
    $lines | ForEach-Object {
        $p = $_ -split "`t"; $k = $p[1] -split ' ', 4
        [pscustomobject]@{ Group = "$($p[0]) $($k[0]) $($k[1])$(if ($p[0] -eq 'file') { ' ' + [IO.Path]::GetExtension($p[2]).ToLower() })"; Root = $k[2..3] -join ' '; File = $p[2] }
    } | Group-Object Group | Sort-Object Count -Descending | ForEach-Object {
        "   $($_.Count) $($_.Name)"
        $_.Group | Select-Object -First $Most | ForEach-Object { "         $($_.File)   <- $($_.Root.Substring(0, [Math]::Min(160, $_.Root.Length)))" }
    }
}
"MSBuild: $($want_.Count) entries; msfastbuild: $($have_.Count)"
Report 'known to MSBuild only' ([Tlogs]::Missing($want_, $have_))
Report 'known to msfastbuild only' ([Tlogs]::Missing($have_, $want_))
