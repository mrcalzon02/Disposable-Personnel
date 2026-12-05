using System;
using System.IO;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Providers;

internal static class TwitchSpeechBridgeTests
{
    internal static void Run()
    {
        const string channel = "fixture-channel", role = "clone.fixture", owner = "scene-one";
        var roles = new ServiceRoleCatalog(new[] { new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
            new ServiceRole(role, "Clone", ServiceBranch.Clone, true, false, true) });
        string root = Directory.CreateTempSubdirectory("dp-native-speech-").FullName;
        RegistryCoordinator worker = null;
        try
        {
            var files = PersonnelDatabaseFiles.InApplicationData(root, channel, "profile");
            using (var journal = files.OpenPersonnel())
                journal.ApplyBatch(new[] { new PersonnelEntry(channel, "visible", "Visible", true, tacticalAllowed: true) },
                    roles, new FirstRole());
            worker = RegistryCoordinator.StartForProfile(files, roles);
            Check(worker.Ready.GetAwaiter().GetResult() == RegistryWorkerPhase.Running, "Fixture registry unavailable.");
            var person = worker.ReadIndex.Find("visible");
            Check(person?.ServiceRoleId == role, "Fixture role missing.");
            long now = 1000;
            var bridge = new TwitchSpeechBridge(() => now);
            var intake = new TwitchChatIntake(worker);
            int reads = 0;
            TwitchChatMetadata Header(string id, string message, long observed)
                => new TwitchChatMetadata(channel, null, id, id, message, observed);
            ChatIntakeResult Send(string id, string message, string line, long observed)
            {
                var header = Header(id, message, observed);
                return intake.Receive(header, new ChatPermissions(false, true, false, bridge.Matches(header)),
                    now, () => { reads++; return line; }, VisibleSpeechRouter.IsSafeText);
            }
            void Tick() => bridge.WorkerTick(intake, now);

            intake.SetEnabled(true, now);
            Check(bridge.Publish(owner, person), "Visible actor not published.");
            Tick();
            now++;
            for (int i = 0; i < 10000; i++)
                Check(!Send("offscreen-" + i, "off-" + i, "Irrelevant", now).SpeechQueued, "Offscreen sender queued.");
            Check(reads == 0 && intake.PendingSpeech == 0 && bridge.Read(owner) == null, "Offscreen chat reached the body path.");
            Check(!Send("visible", "unsafe", "<b>markup</b>", now).SpeechQueued, "Unsafe content accepted.");
            now++;
            Check(Send("visible", "one", "First visible line.", now).SpeechQueued, "Visible message was rejected.");
            Tick();
            var first = bridge.Read(owner);
            Check(first?.Text == "First visible line." && bridge.Read("other-scene") == null, "Wrong projection scope.");
            now++;
            bridge.Publish(owner, person); Tick();
            Check(ReferenceEquals(first, bridge.Read(owner)), "Heartbeat unnecessarily replaced current bubble.");
            intake.DeleteMessage("one", now); Tick();
            Check(bridge.Read(owner) == null, "Moderation deletion did not clear the projection.");
            now++;
            Check(bridge.Publish(owner, person), "Heartbeat after deletion failed.");
            bridge.Hide(owner);
            Check(bridge.Read(owner) == null && !bridge.Matches(Header("visible", "hidden", now)), "Hide was not immediate.");
            Tick();
            now++;
            Check(bridge.Publish(owner, person), "Actor could not reenter.");
            Tick();
            Check(!Send("visible", "pre-visible", "Old line", now - 1).SpeechQueued, "Previsibility chat was replayed.");
            now++;
            Check(Send("visible", "two", "Fresh line", now).SpeechQueued, "Fresh reentry line rejected.");
            Tick();
            Check(bridge.Read(owner)?.Text == "Fresh line", "Reentry did not render fresh message.");
            now += TwitchSpeechBridge.HeartbeatLifetimeMs;
            Check(bridge.Read(owner) == null && !bridge.Matches(Header("visible", "expired", now)), "Expired heartbeat retained speech.");
            Tick();
            now++;
            bridge.Publish("scene-two", person); Tick();
            bridge.Hide(owner);
            now++;
            Check(Send("visible", "three", "New scene", now).SpeechQueued, "Old scene hide cleared the new owner.");
            Tick();
            Check(bridge.Read("scene-two")?.Text == "New scene", "New scene projection missing.");
            intake.SetEnabled(false, now); Tick();
            Check(bridge.Read("scene-two") == null, "Disconnect retained delivered speech.");
            now++;
            intake.SetEnabled(true, now); Tick();
            Check(bridge.Read("scene-two") == null, "Reconnect revived an old bubble.");
            now++;
            Check(Send("visible", "four", "After reconnect", now).SpeechQueued, "Reconnected visibility did not establish fresh ticket.");
            Tick();
            Check(bridge.Read("scene-two")?.Text == "After reconnect", "Reconnected message not visible.");
            intake.RemoveSpeaker("visible", now); Tick();
            Check(bridge.Read("scene-two") == null, "Moderation user clear retained bubble.");
            bridge.Clear();
            Check(bridge.Read("scene-two") == null && !bridge.Matches(Header("visible", "disabled", now)), "Emergency clear failed.");
        }
        finally
        {
            if (worker != null) { worker.RequestStop(); worker.Completion.GetAwaiter().GetResult(); }
            Directory.Delete(root, true);
        }
    }

    private sealed class FirstRole : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
