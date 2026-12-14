// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Reflection;
using System.Runtime.InteropServices;

namespace SimpleHPSDR.IqSources;

/// <summary>
/// The vendor libraries (SDRplay's API, librtlsdr) are installed outside the places .NET looks.
/// .NET takes one import resolver per assembly, so each binding adds its library's candidate
/// paths here and this one resolver serves them all.
/// </summary>
internal static class NativeResolver
{
    private static readonly Dictionary<string, Func<IEnumerable<string>>> Candidates = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static bool _registered;

    /// <summary>Have <paramref name="libraryName"/> (as a LibraryImport names it) looked for in these places, in order.</summary>
    public static void Add(string libraryName, Func<IEnumerable<string>> candidates)
    {
        lock (Gate)
        {
            Candidates[libraryName] = candidates;
            if (_registered) return;
            NativeLibrary.SetDllImportResolver(typeof(NativeResolver).Assembly, Resolve);
            _registered = true;
        }
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        Func<IEnumerable<string>>? list;
        lock (Gate) Candidates.TryGetValue(name, out list);
        if (list is null) return 0;
        foreach (string c in list())
            if (NativeLibrary.TryLoad(c, out nint handle)) return handle;
        return 0;
    }
}
