// Resonance Toolkit: Studio - the keys the game's archives are opened with, from a public address. The values are never logged.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.UE4.Objects.Core.Misc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace ResonanceStudio.Base;

public sealed class DynamicKey
{
    public string Name, Guid, Key;
}

/// <summary>One answer of the key address: the main key and the keys of single archives.</summary>
public sealed class KeySet
{
    public string Main = "";
    public List<DynamicKey> Dynamic = new();

    [JsonIgnore] public bool IsValid => Main is { Length: 66 } || Dynamic is { Count: > 0 };

    /// <summary>From { mainKey, dynamicKeys: [{ name, guid, key }] }, or null.</summary>
    public static KeySet Read(JToken t) => t is JObject o ? Read(o["mainKey"], o["dynamicKeys"]) : null;

    public static KeySet Read(JToken main, JToken dynamic) => new()
    {
        Main = Fix((string)main),
        Dynamic = (dynamic as JArray ?? new JArray()).OfType<JObject>().Where(k => k["guid"] != null && k["key"] != null)
                  .Select(k => new DynamicKey { Name = (string)k["name"], Guid = (string)k["guid"], Key = Fix((string)k["key"]) })
                  .Where(k => k.Key.Length == 66).ToList(),
    };

    /// <summary>A key as 0x and 64 hexadecimal digits, or "" when it is none.</summary>
    public static string Fix(string key)
    {
        string k = (key ?? "").Trim();
        if (k.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) k = k.Substring(2);
        return k.Length == 64 && k.All(Uri.IsHexDigit) ? "0x" + k.ToUpperInvariant() : "";
    }

    /// <summary>The keys as the archives take them; an unreadable one is left out.</summary>
    public IEnumerable<KeyValuePair<FGuid, FAesKey>> ForArchives()
    {
        if (Main is { Length: 66 }) yield return new(new FGuid(), new FAesKey(Main));
        foreach (var k in Dynamic ?? new())
        {
            FGuid guid;
            try { guid = new FGuid(k.Guid); } catch (Exception) { continue; }
            yield return new(guid, new FAesKey(k.Key));
        }
    }
}

public static class GameKeys
{
    private static readonly HttpClient Client = NewClient();

    private static HttpClient NewClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ResonanceToolkitStudio");
        return c;
    }

    /// <summary>Asks the address in the settings, then the usual one when it differs, and keeps the first good answer in the settings.
    /// True when keys came.</summary>
    public static async Task<bool> Fetch(CancellationToken token = default)
    {
        var s = StudioSettings.Now;
        var addresses = new List<(string Url, string Path)> { (s.KeyAddress, s.KeyPath) };
        if (s.KeyAddress != StudioSettings.DefaultKeyAddress || s.KeyPath != StudioSettings.DefaultKeyPath) addresses.Add((StudioSettings.DefaultKeyAddress, StudioSettings.DefaultKeyPath));
        foreach (var (url, path) in addresses)
        {
            try
            {
                using var answer = await Client.GetAsync(url, token).ConfigureAwait(false);
                Log.Information("Keys: {Url} answered {Status}", url, (int)answer.StatusCode);
                if (!answer.IsSuccessStatusCode) continue;
                var parts = JToken.Parse(await answer.Content.ReadAsStringAsync(token).ConfigureAwait(false)).SelectTokens(path).ToArray();
                var keys = KeySet.Read(parts.ElementAtOrDefault(0), parts.ElementAtOrDefault(1));
                if (!keys.IsValid) { Log.Warning("Keys: the answer held no usable key"); continue; }
                s.Keys = keys;
                s.KeysDate = DateTime.Today;
                s.Save();
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { Log.Warning("Keys: no usable answer from {Url} ({Error})", url, e.GetType().Name); }   // the type only: a parser's message can quote the text
        }
        return false;
    }
}
