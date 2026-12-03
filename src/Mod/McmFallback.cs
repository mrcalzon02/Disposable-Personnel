using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DisposablePersonnel.Mod
{
    internal static class McmFallback
    {
        private const string DisplayName = "Disposable Personnel";
        private const string AccessMessage = "Open the Disposable Personnel panel with the button at the upper right.";
        private const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;
        private static Action<MonoBehaviour, Func<bool>> attachPanel;
        private static bool attempted;

        internal static void Initialize(Action<MonoBehaviour, Func<bool>> attachOfflinePanel)
        {
            if (attempted) return;
            var mcm = Array.Find(AppDomain.CurrentDomain.GetAssemblies(),
                assembly => assembly.GetName().Name == "MCM");
            if (mcm == null) return;
            attempted = true;

            try
            {
                // MCM's current typed config API supports display rows, but
                // no action row. Mount the real controls on its native view.
                var menu = mcm.GetType("ModConfigMenu.ModConfigMenu", true);
                var start = menu.GetMethod("Start", BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (!typeof(MonoBehaviour).IsAssignableFrom(menu) || start?.ReturnType != typeof(void))
                    throw new MissingMethodException();

                var postfix = typeof(McmFallback).GetMethod(nameof(AfterMenuStarted),
                    BindingFlags.NonPublic | BindingFlags.Static);
                attachPanel = attachOfflinePanel;
                new Harmony("mrcalzon02.disposablepersonnel.mcm").Patch(start, postfix: new HarmonyMethod(postfix));
            }
            catch (Exception)
            {
                Debug.LogWarning("[Disposable Personnel] MCM navigation unavailable.");
                return;
            }

            try
            {
                RegisterReadOnlyEntry(mcm);
            }
            catch (Exception)
            {
                Debug.LogWarning("[Disposable Personnel] MCM list entry unavailable.");
            }
        }

        private static void AfterMenuStarted(object __instance)
        {
            if (__instance is MonoBehaviour menu && menu != null)
                attachPanel?.Invoke(menu, () => menu.isActiveAndEnabled);
        }

        private static void RegisterReadOnlyEntry(Assembly mcm)
        {
            var api = mcm.GetType("ModConfigMenu.ModConfigMenuAPI", true);
            var config = mcm.GetType("ModConfigMenu.Contracts.IConfigValue", true);
            var text = mcm.GetType("ModConfigMenu.Implementations.StringConfig", true);
            var metadata = mcm.GetType("ModConfigMenu.MetaData", true);
            var callbackType = api.GetNestedType("ConfigStoredDelegate", BindingFlags.Public);
            if (callbackType == null) throw new MissingMemberException();

            var listType = typeof(List<>).MakeGenericType(config);
            var register = api.GetMethod("RegisterModConfig", PublicStatic, null,
                new[] { typeof(string), listType, callbackType }, null);
            if (register?.ReturnType != typeof(void)) throw new MissingMethodException();

            var row = Activator.CreateInstance(text, "offline_access", AccessMessage, string.Empty);
            var properties = (IList)config.GetProperty("Properties").GetValue(row);
            properties.Add(Activator.CreateInstance(metadata, "default", AccessMessage));
            var entries = (IList)Activator.CreateInstance(listType);
            entries.Add(row);

            var callback = typeof(McmFallback).GetMethod(nameof(StoreReadOnlyEntry),
                BindingFlags.NonPublic | BindingFlags.Static);
            register.Invoke(null, new object[] { DisplayName, entries, Delegate.CreateDelegate(callbackType, callback) });
        }

        private static bool StoreReadOnlyEntry(Dictionary<string, object> values, out string feedback)
        {
            feedback = string.Empty;
            return true;
        }
    }
}
