using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Presentation;

internal static class RosterBrowserTests
{
    private static void Check(bool value,string detail)
    { if(!value)throw new Exception(detail); }

    private static void Ready(RosterBrowser browser)
    {
        Check(SpinWait.SpinUntil(()=>{
            browser.Tick();
            return browser.View.Phase==RosterBrowserPhase.Ready || browser.View.Phase==RosterBrowserPhase.Failed;
        },TimeSpan.FromSeconds(20)),"Roster query timed out");
        Check(browser.View.Phase==RosterBrowserPhase.Ready,"Roster query failed");
    }

    internal static void Run()
    {
        var root=Directory.CreateTempSubdirectory("dp-hr-browser-").FullName;
        var files=PersonnelDatabaseFiles.InApplicationData(root,"channel","profile");
        var roles=new ServiceRoleCatalog(new[]{new ServiceRole("crew","Crew",ServiceBranch.Crew,true,true,false)});
        try
        {
            using(var browser=new RosterBrowser(files,roles))
            {
                browser.Open();Ready(browser);
                Check(browser.View.Page.TotalRegistered==0&&!Directory.Exists(files.DirectoryPath),"Reading an absent roster must not create files");
                browser.Close();
            }
            var job=PersonnelImportJob.StartForProfile(files,roles,()=>Enumerable.Range(0,2000).Select(i=>
                new PersonnelEntry("channel","person-"+i,"Crew "+i.ToString("D4"),true)),2000,32,1);
            Check(job.Completion.GetAwaiter().GetResult().Phase==ImportPhase.Completed,"Import failed");
            using(var owner=files.OpenPersonnel())
            {
                var retire=new PreferenceCommand("channel","profile","person-1999","retire",0,PreferenceAction.RetireAll);
                Check(owner.ApplyPreference(retire)==PreferenceOutcome.Applied,"Retire");
                var unregistered=new PreferenceCommand("channel","profile","never-enlisted","suppress",0,PreferenceAction.RetireAll);
                Check(owner.ApplyPreference(unregistered)==PreferenceOutcome.Applied,"Private restriction");
                var snapshot=PersonnelRosterReader.Read(files,roles);
                Check(snapshot.Count==2000&&snapshot.JournalRevision==owner.Revision&&snapshot.ParticipationFor("never-enlisted")==ParticipationMode.Retired,
                    "Read-only snapshot while writer is open");
                using(var db=new SqliteStore(files.PersonnelPath,readOnly:true))
                {
                    bool denied=false;
                    try { db.Execute("DELETE FROM dp_personnel"); }
                    catch(SqliteStoreException){denied=true;}
                    Check(denied,"Read-only store accepted write");
                }
                // A finished import may retain an older index. Explicit
                // refresh reads the database, not the cached import snapshot.
                using(var browser=new RosterBrowser(files,roles,()=>job.ReadIndex))
                {
                    browser.Open();Ready(browser);
                    Check(browser.View.Page.Rows.Count==RosterBrowser.PageSize&&browser.View.Page.TotalRegistered==2000,"Fixed page");
                    browser.Next();Ready(browser);
                    Check(browser.View.Page.Offset==8&&browser.View.Page.Rows[0].Person.Alias=="Crew 0008","Next page");
                    browser.Previous();Ready(browser);
                    Check(browser.View.Page.Offset==0,"Previous page");
                    browser.SetFilter("1999",HrEligibilityFilter.Eligible);Ready(browser);
                    Check(browser.View.Page.TotalMatches==0,"Eligible filter");
                    browser.SetFilter("1999",HrEligibilityFilter.Inactive);Ready(browser);
                    Check(browser.View.Page.Rows.Single().Person.ViewerId=="person-1999","Inactive filter");
                    browser.SetFilter("0001",HrEligibilityFilter.All);
                    browser.SetFilter("1998",HrEligibilityFilter.All);Ready(browser);
                    Check(browser.View.Page.Rows.Single().Person.ViewerId=="person-1998","Latest filter wins");
                    browser.Close();browser.Tick();
                    Check(browser.View.Phase==RosterBrowserPhase.Closed&&browser.View.Page==null,"Close clears rows");
                    browser.Open();Ready(browser);
                    Check(browser.View.Page.Rows.Single().Person.ViewerId=="person-1998","Reopen preserves filter");
                    owner.ApplyBatch(new[]{new PersonnelEntry("channel","new","Crew New",true)},roles,new Random(4));
                    browser.SetFilter("New",HrEligibilityFilter.All);Ready(browser);
                    Check(browser.View.Page.TotalMatches==0,"Old committed snapshot");
                    browser.Refresh();Ready(browser);
                    Check(browser.View.Page.Rows.Single().Person.ViewerId=="new","Refresh observes committed update");
                }
                Check(owner.Count==2001,"HR reader changed roster");
            }
            // Wrong file at the expected path fails rather than opening another account.
            var foreign=PersonnelDatabaseFiles.InApplicationData(root,"foreign","profile");
            using(var owner=foreign.OpenPersonnel()){}
            File.Copy(foreign.PersonnelPath,files.PersonnelPath,true);
            using(var browser=new RosterBrowser(files,roles))
            {
                browser.Open();
                Check(SpinWait.SpinUntil(()=>{browser.Tick();return browser.View.Phase==RosterBrowserPhase.Failed;},TimeSpan.FromSeconds(20)),
                    "Wrong scope must fail closed");
                Check(browser.View.Page==null,"Foreign roster displayed");
            }
        }
        finally { Directory.Delete(root,true); }
    }

    internal static void LiveSnapshotDuringImport()
    {
        var deadline = TimeSpan.FromSeconds(20);
        var root = Directory.CreateTempSubdirectory("dp-hr-live-").FullName;
        var files = PersonnelDatabaseFiles.InApplicationData(root, "channel", "profile");
        var roles = new ServiceRoleCatalog(new[] { new ServiceRole("crew", "Crew", ServiceBranch.Crew, true, true, false) });
        int batchSize = RosterBrowser.PageSize + 4;
        int matchesPerBatch = batchSize - 2;
        using var betweenBatches = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        PersonnelImportJob job = null;

        IEnumerable<PersonnelEntry> Source()
        {
            for (int i = 0; i < batchSize * 2; i++)
            {
                if (i == batchSize)
                {
                    betweenBatches.Set();
                    if (!release.Wait(deadline)) throw new TimeoutException();
                }
                string prefix = i % batchSize < matchesPerBatch ? "Alpha " : "Other ";
                yield return new PersonnelEntry(files.ChannelId, "person-" + i, prefix + i.ToString("D4"), true);
            }
        }

        try
        {
            using var browser = new RosterBrowser(files, roles, () => job?.ReadIndex);
            browser.Open();
            Ready(browser);
            Check(browser.View.Page.TotalRegistered == 0, "The browser did not start from an empty roster.");
            browser.SetFilter("Other", HrEligibilityFilter.All);
            browser.SetFilter("Alpha", HrEligibilityFilter.All);

            job = PersonnelImportJob.StartForProfile(files, roles, Source, batchSize * 2, batchSize, 1);
            Check(betweenBatches.Wait(deadline) && !job.Completion.IsCompleted && job.ReadIndex.Count == batchSize,
                "The first SQLite batch was not published during the import.");
            Ready(browser);
            var intermediate = browser.View.Page;
            Check(intermediate.TotalRegistered == batchSize && intermediate.TotalMatches == matchesPerBatch &&
                intermediate.Rows.Count == RosterBrowser.PageSize &&
                intermediate.Rows.All(row => row.Person.Alias.StartsWith("Alpha ", StringComparison.Ordinal)),
                "The open browser did not apply its latest filter to the intermediate committed roster.");

            browser.Next();
            Ready(browser);
            var secondPage = browser.View.Page;
            Check(secondPage.Offset == RosterBrowser.PageSize && secondPage.Rows.Count == matchesPerBatch - RosterBrowser.PageSize,
                "The intermediate roster did not expose the partial next page.");

            release.Set();
            Check(job.Completion.WaitAsync(deadline).GetAwaiter().GetResult().Phase == ImportPhase.Completed,
                "The final SQLite batch did not commit.");
            Ready(browser);
            var complete = browser.View.Page;
            Check(complete.TotalRegistered == batchSize * 2 && complete.TotalMatches == matchesPerBatch * 2 &&
                complete.Offset == secondPage.Offset && complete.Rows.Count == RosterBrowser.PageSize &&
                complete.Rows.All(row => row.Person.Alias.StartsWith("Alpha ", StringComparison.Ordinal)) &&
                complete.Rows.Any(row => row.Person.ViewerId == "person-" + batchSize),
                "The final snapshot did not update the current bounded page and preserve the latest filter.");
        }
        finally
        {
            job?.RequestCancel();
            release.Set();
            job?.Completion.WaitAsync(deadline).GetAwaiter().GetResult();
            Directory.Delete(root, true);
        }
    }
}
