using System;
using System.IO;
using System.Reflection;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Presentation;
using HarmonyLib;
using MGSC;
using UnityEngine;

namespace DisposablePersonnel.Mod
{
    public static class Plugin
    {
        private const string OwnerId = "mrcalzon02.disposablepersonnel";
        private static OfflineImportPanel offlineImport;
        private static PersonnelDatabaseFiles databaseFiles;
        private static ServiceRoleCatalog roleCatalog;
        private static bool hookInstalled;

        [Hook(ModHookType.AfterBootstrap)]
        public static void AfterBootstrap(IModContext context)
        {
            if (hookInstalled) return;
            try
            {
                InstallOptionsHook();
            }
            catch (Exception)
            {
                Debug.LogWarning("[Disposable Personnel] Options hook unavailable.");
            }
        }

        [Hook(ModHookType.MainMenuStarted)]
        public static void MainMenuStarted(IModContext context)
        {
            McmFallback.Initialize(AttachOfflinePanel);
        }

        private static void InstallOptionsHook()
        {
            // Quasimorph opens the same Settings view through its Show method.
            // Require the exact discovered ABI before attaching anything.
            const BindingFlags settingsMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            var settingsType = typeof(GameSettingsScreen);
            var show = settingsType.GetMethod(nameof(GameSettingsScreen.Show), settingsMembers, null,
                new[] { typeof(Action) }, null);
            var visible = settingsType.GetProperty(nameof(GameSettingsScreen.IsViewActive), settingsMembers);
            if (show == null || show.ReturnType != typeof(void) || visible?.PropertyType != typeof(bool) ||
                visible.GetGetMethod() == null)
                throw new MissingMemberException();
            var postfix = typeof(Plugin).GetMethod(nameof(AfterOptionsShow), BindingFlags.Static | BindingFlags.NonPublic);
            new Harmony(OwnerId).Patch(show, postfix: new HarmonyMethod(postfix));
            hookInstalled = true;
            Debug.Log("[Disposable Personnel] Options hook registered.");
        }

        private static void AfterOptionsShow(GameSettingsScreen __instance)
            => AttachOfflinePanel(__instance, () => __instance.IsViewActive);

        private static void AttachOfflinePanel(MonoBehaviour host, Func<bool> isVisible)
        {
            OfflinePersonnelOptions options = null;
            try
            {
                if (host == null || host.GetComponent<OfflinePersonnelOptions>() != null) return;
                if (offlineImport == null)
                {
                    string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                        Environment.SpecialFolderOption.DoNotVerify);
                    var files = PersonnelDatabaseFiles.InApplicationData(appData, "local-offline", "default");
                    var roles = new ServiceRoleCatalog(new[]
                    {
                        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false)
                    });
                    string source = Path.Combine(appData, "DisposablePersonnel", "offline-names.txt");
                    databaseFiles = files;
                    roleCatalog = roles;
                    offlineImport = new OfflineImportPanel(files, roles, source);
                    Application.quitting += StopImport;
                }

                options = host.gameObject.AddComponent<OfflinePersonnelOptions>();
                options.Initialize(offlineImport, new RosterBrowser(databaseFiles, roleCatalog, () => offlineImport.ReadIndex), isVisible);
                Debug.Log("[Disposable Personnel] Offline personnel panel attached.");
            }
            catch (Exception)
            {
                if (options != null)
                {
                    options.enabled = false;
                    UnityEngine.Object.Destroy(options);
                }
                Debug.LogWarning("[Disposable Personnel] Offline import controls unavailable.");
            }
        }

        private static void StopImport()
        {
            Application.quitting -= StopImport;
            // The game's quit callback must not wait for a worker. The active
            // transaction can finish normally, or SQLite rolls it back on reopen.
            _ = offlineImport.StopAsync();
        }
    }
}
