using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class ImportControlsTests
{
    private const string Channel = "test-channel";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[] {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false)
    });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("dp-import-controls-").FullName;
        try
        {
            PauseBetweenBatches(PersonnelDatabaseFiles.InApplicationData(root, Channel, "resume"), false);
            PauseBetweenBatches(PersonnelDatabaseFiles.InApplicationData(root, Channel, "cancel"), true);
            CompletionWinsAtEof(PersonnelDatabaseFiles.InApplicationData(root, Channel, "eof"));
            ImportOfflineFile(PersonnelDatabaseFiles.InApplicationData(root, Channel, "offline"), root);
        }
        finally { Directory.Delete(root, true); }
    }

    private static PersonnelEntry Row(int index) => new PersonnelEntry(Channel, "crew-" + index, "Crew " + index, true);

    private static void PauseBetweenBatches(PersonnelDatabaseFiles files, bool cancel)
    {
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IEnumerable<PersonnelEntry> Source()
        {
            for (int index = 0; index < 12; index++)
            {
                if (index == 4)
                {
                    reading.Set();
                    if (!release.Wait(Deadline)) throw new TimeoutException();
                }
                yield return Row(index);
            }
        }

        long? total = cancel ? null : 12;
        var job = PersonnelImportJob.StartForProfile(files, Roles, Source, total, batchSize: 4);
        try
        {
            Check(reading.Wait(Deadline), "Import never reached its second read batch.");
            Check(job.Status.Phase == ImportPhase.Processing && job.Status.TotalRows == total,
                "An active import did not show processing with the correct total semantics.");
            job.RequestPause();
            release.Set();
            Check(SpinWait.SpinUntil(() => job.Status.Phase == ImportPhase.Paused, Deadline),
                "Import did not stop at the next batch boundary.");
            var paused = job.Status;
            Check(paused.RowsRead == 8 && paused.HandledRows == 4 && paused.Registration.Pending == 4 &&
                paused.TotalRows == total &&
                job.ReadIndex.Count == 4 && !job.Completion.IsCompleted,
                "Pause committed unverified rows or lost the batch waiting to be written.");

            if (cancel) job.RequestCancel();
            else job.RequestResume();
            var result = job.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
            var expectedRows = cancel ? 4 : 12;
            Check(result.Phase == (cancel ? ImportPhase.Canceled : ImportPhase.Completed) &&
                result.HandledRows == expectedRows && result.Registration.Created == expectedRows &&
                (result.Fraction == 1) == !cancel,
                "Resuming or canceling did not preserve committed progress.");
            using var reopened = files.OpenPersonnel();
            Check(reopened.Count == expectedRows && (reopened.Find("crew-4") == null) == cancel,
                "The reopened SQLite roster disagrees with the terminal progress.");
        }
        finally
        {
            job.RequestCancel();
            release.Set();
            job.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
        }
    }

    private static void CompletionWinsAtEof(PersonnelDatabaseFiles files)
    {
        using var readingEof = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IEnumerable<PersonnelEntry> Source()
        {
            yield return Row(0);
            readingEof.Set();
            if (!release.Wait(Deadline)) throw new TimeoutException();
        }

        var job = PersonnelImportJob.StartForProfile(files, Roles, Source, 1, batchSize: 1);
        try
        {
            Check(readingEof.Wait(Deadline), "Import never reached the end of the source.");
            job.RequestPause();
            release.Set();
            var done = job.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(done.Phase == ImportPhase.Completed && done.HandledRows == 1 && done.Fraction == 1,
                "A late pause interrupted import after the final committed row.");
        }
        finally
        {
            job.RequestCancel();
            release.Set();
            job.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
        }
    }

    private static void ImportOfflineFile(PersonnelDatabaseFiles files, string root)
    {
        var file = Path.Combine(root, "offline-names.txt");
        File.WriteAllLines(file, Enumerable.Range(0, 2000).Select(index => "Crew alias " + index));
        var job = PersonnelImportJob.StartOfflineNamesForProfile(files, Roles, file, batchSize: 32);
        var done = job.Completion.WaitAsync(Deadline).GetAwaiter().GetResult();
        Check(done.Phase == ImportPhase.Completed && done.TotalRows == 2000 && done.HandledRows == 2000 &&
            done.PeakPending <= 32 && job.ReadIndex.Count == 2000,
            "The offline file import did not use the bounded SQLite worker.");
    }
}
