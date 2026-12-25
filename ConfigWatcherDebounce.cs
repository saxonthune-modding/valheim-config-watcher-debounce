using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace ConfigWatcherDebounce
{
    // Many mods copy a template that reloads their whole config from a FileSystemWatcher event.
    // On Linux, Mono reports one Changed event per 4 KB written, so saving SouthsilArmor's 600 KB
    // config triggered about 150 full reloads on the main thread: roughly 25 seconds of frozen game,
    // long enough for the server to drop the connection. Windows merges those events, which is why
    // the problem only shows up here. This plugin runs each mod's handler once, after the events stop.
    [BepInPlugin(Guid, "Config Watcher Debounce", "0.2.0")]
    public class ConfigWatcherDebouncePlugin : BaseUnityPlugin
    {
        const string Guid = "local.configwatcherdebounce";
        const string HandlerName = "ReadConfigValues";
        const float QuietSeconds = 1f;

        // The template's newer version (Feb 2025) throttles reloads with this field and saves the config
        // inside the handler. Deferring such a handler lets the events from its own save past the throttle,
        // so it reloads and saves again every second, forever. Those mods already avoid the storm.
        const string ThrottleField = "_lastConfigReloadTime";

        class Pending
        {
            public object Key;
            public object Instance;
            public MethodBase Handler;
            public object Sender;
            public FileSystemEventArgs Args;
            public float RunAt;
            public int Merged;
        }

        static readonly Dictionary<object, Pending> PendingByMod = new Dictionary<object, Pending>();
        static readonly object Gate = new object();
        static bool replaying;

        void Start()
        {
            var harmony = new Harmony(Guid);
            var prefix = new HarmonyMethod(typeof(ConfigWatcherDebouncePlugin), nameof(Defer));
            var handlerArgs = new[] { typeof(object), typeof(FileSystemEventArgs) };
            var patched = new List<string>();
            var throttled = new List<string>();
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                var type = info.Instance?.GetType();
                if (type == null || type == GetType()) continue;
                var handler = type.GetMethod(HandlerName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, handlerArgs, null);
                if (handler == null) continue;
                if (AccessTools.Field(type, ThrottleField) != null)
                {
                    throttled.Add(info.Metadata.Name);
                    continue;
                }
                try
                {
                    harmony.Patch(handler, prefix: prefix);
                    patched.Add(info.Metadata.Name);
                }
                catch (Exception e)
                {
                    Logger.LogWarning($"Could not patch {info.Metadata.Name}: {e.Message}");
                }
            }
            patched.AddRange(PatchLocalReloads(harmony, prefix));
            Logger.LogInfo($"Debouncing config file watchers in {patched.Count} mods: {string.Join(", ", patched)}");
            if (throttled.Count > 0) Logger.LogInfo($"Left alone, already throttled: {string.Join(", ", throttled)}");
        }

        // TherzieLibrary's ModConfig.WatchFile (used by Warfare 2.0.0, with a config of about 4,200 entries) reloads
        // from a local function, which the compiler names "<WatchFile>g__Reload|<n>" on a closure class. One file
        // save froze the game for 95 s during a join.
        const string LocalReloadPrefix = "<WatchFile>g__Reload";

        IEnumerable<string> PatchLocalReloads(Harmony harmony, HarmonyMethod prefix)
        {
            var done = new List<string>();
            foreach (var assembly in Chainloader.PluginInfos.Values.Select(i => i.Instance?.GetType().Assembly)
                         .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == "TherzieLibrary"))
                         .Where(a => a != null).Distinct())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var type in types)
                {
                    foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (!method.Name.StartsWith(LocalReloadPrefix)) continue;
                        var parameters = method.GetParameters();
                        if (parameters.Length != 2 || !typeof(FileSystemEventArgs).IsAssignableFrom(parameters[1].ParameterType)) continue;
                        try
                        {
                            harmony.Patch(method, prefix: prefix);
                            done.Add($"{assembly.GetName().Name} (WatchFile)");
                        }
                        catch (Exception e)
                        {
                            Logger.LogWarning($"Could not patch {assembly.GetName().Name} {method.Name}: {e.Message}");
                        }
                    }
                }
            }
            return done;
        }

        static bool Defer(object __instance, MethodBase __originalMethod, object[] __args)
        {
            if (replaying) return true;
            object key = __instance ?? __originalMethod;
            lock (Gate)
            {
                if (PendingByMod.TryGetValue(key, out var pending))
                {
                    pending.Sender = __args[0];
                    pending.Args = __args[1] as FileSystemEventArgs;
                    pending.RunAt = Time.realtimeSinceStartup + QuietSeconds;
                    pending.Merged++;
                }
                else
                {
                    PendingByMod[key] = new Pending
                    {
                        Key = key, Instance = __instance, Handler = __originalMethod, Sender = __args[0], Args = __args[1] as FileSystemEventArgs,
                        RunAt = Time.realtimeSinceStartup + QuietSeconds,
                    };
                }
            }
            return false;
        }

        static string Label(Pending p) => p.Handler.DeclaringType?.DeclaringType?.Name is string outer && p.Handler.Name.StartsWith(LocalReloadPrefix)
            ? $"{outer}.WatchFile" : p.Handler.DeclaringType?.Name ?? p.Handler.Name;

        void Update()
        {
            List<Pending> due;
            lock (Gate)
            {
                if (PendingByMod.Count == 0) return;
                float now = Time.realtimeSinceStartup;
                due = PendingByMod.Values.Where(p => p.RunAt <= now).ToList();
                foreach (var p in due) PendingByMod.Remove(p.Key);
            }
            foreach (var p in due)
            {
                if (p.Merged > 0) Logger.LogDebug($"{Label(p)}: merged {p.Merged + 1} watcher events into one reload");
                replaying = true;
                try { p.Handler.Invoke(p.Instance, new[] { p.Sender, p.Args }); }
                catch (Exception e) { Logger.LogWarning($"{Label(p)}.{p.Handler.Name} failed: {e.InnerException?.Message ?? e.Message}"); }
                finally { replaying = false; }
            }
        }
    }
}
