using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Persistence
{
    public enum RegistryWorkerPhase { Opening, Running, Draining, Stopped, Failed }
    public enum CommandAdmission { Queued, Coalesced, Full, Closed, Rejected, Conflict }
    public enum CommandPhase { Queued, Executing, Completed, NotExecuted, Uncertain }

    public sealed class RegistryCommandResult
    {
        public CommandPhase Phase { get; }
        public PreferenceOutcome? Outcome { get; }
        public RegistrationOutcome? EnrollmentOutcome { get; }
        public PersonnelPreferenceSnapshot Current { get; }
        internal RegistryCommandResult(CommandPhase phase,PreferenceOutcome? outcome=null,
            PersonnelPreferenceSnapshot current=null,RegistrationOutcome? enrollmentOutcome=null)
        { Phase=phase;Outcome=outcome;Current=current;EnrollmentOutcome=enrollmentOutcome; }
        public bool Terminal => Phase==CommandPhase.Completed||Phase==CommandPhase.NotExecuted||Phase==CommandPhase.Uncertain;
    }

    // Volatile ticket only. Queued does not mean durable. Keep operation ID
    // when retrying after process loss. Only Completed + Applied/Duplicate
    // proves an applied journal receipt. Current may reflect a later decision.
    public sealed class RegistryCommandTicket
    {
        internal PreferenceCommand Command { get; }
        internal PersonnelEntry Enrollment { get; }
        private RegistryCommandResult result=new RegistryCommandResult(CommandPhase.Queued);
        public string OperationId { get; }
        public RegistryCommandResult Result => Volatile.Read(ref result);
        internal RegistryCommandTicket(PreferenceCommand command){Command=command;OperationId=command.OperationId;}
        internal RegistryCommandTicket(string operationId,PersonnelEntry enrollment)
        {OperationId=operationId;Enrollment=enrollment;}
        internal void Publish(RegistryCommandResult next){Volatile.Write(ref result,next);}
    }

    public sealed class RegistryWorkerStatus
    {
        public RegistryWorkerPhase Phase { get; }
        public bool RegistrationPaused { get; }
        public RegistrationProgress Registration { get; }
        public int CommandsPending { get; }
        public long CommandsCompleted { get; }
        public long CommandBackpressure { get; }
        public int PeakRegistrationPending { get; }
        public int PeakCommandsPending { get; }
        public long? CommittedRevision { get; }
        public string ErrorCode { get; }
        internal RegistryWorkerStatus(RegistryWorkerPhase phase,bool paused,RegistrationProgress registration,
            int pending,long completed,long backpressure,int peakRegistration,int peakCommands,
            long? revision,string error)
        {
            Phase=phase;RegistrationPaused=paused;Registration=registration;CommandsPending=pending;
            CommandsCompleted=completed;CommandBackpressure=backpressure;PeakRegistrationPending=peakRegistration;
            PeakCommandsPending=peakCommands;CommittedRevision=revision;ErrorCode=error;
        }
    }

    // Long-lived local registry owner. The only critical section is bounded
    // queue/ticket metadata; never hold it during disk I/O or index construction.
    // All producers must already be authenticated/authorized. No Unity calls,
    // network calls, provider debits, durable provider inbox or critical outbox.
    // Do not open a second PersonnelImportJob on this journal concurrently.
    public sealed class RegistryCoordinator
    {
        public const int MaximumCommands=256;
        public const int CommandBurstLimit=8;
        private readonly object gate=new object();
        private readonly AudienceRegistrationQueue registration;
        private readonly Queue<RegistryCommandTicket> commands=new Queue<RegistryCommandTicket>();
        private readonly Dictionary<string,RegistryCommandTicket> activeCommands=
            new Dictionary<string,RegistryCommandTicket>(StringComparer.Ordinal);
        private readonly ServiceRoleCatalog catalog;
        // At most one entry per active restrictive ticket, not per chatter.
        private readonly Dictionary<string,int> pendingRetirement=new Dictionary<string,int>(StringComparer.Ordinal);
        private readonly Dictionary<string,int> pendingCrewOnly=new Dictionary<string,int>(StringComparer.Ordinal);
        private readonly int commandCapacity;
        private readonly Stopwatch clock=new Stopwatch();
        private bool accepting=true,paused;
        private long commandsCompleted,commandBackpressure;
        private int peakRegistration,peakCommands;
        private long lastStatus=-250,lastIndex=-1000;
        private long? committedRevision;
        private RegistryCommandTicket inFlight;
        private RegistryWorkerStatus status;
        private PersonnelReadIndex readIndex;
        private readonly TaskCompletionSource<RegistryWorkerPhase> ready =
            new TaskCompletionSource<RegistryWorkerPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ChannelId { get; }
        public string ProfileId { get; }
        public PersonnelDatabaseFiles DatabaseFiles { get; }
        public RegistryWorkerStatus Status => Volatile.Read(ref status);
        public PersonnelReadIndex ReadIndex => Volatile.Read(ref readIndex);
        // Running means the initial committed index is available to readers.
        public Task<RegistryWorkerPhase> Ready => ready.Task;
        public Task<RegistryWorkerPhase> Completion { get; }

        private RegistryCoordinator(Func<PersonnelJournal> openJournal,string channel,string profile,ServiceRoleCatalog catalog,
            int capacity,int batchSize,int commandCapacity,int seed,PersonnelDatabaseFiles databaseFiles=null)
        {
            if(openJournal==null||string.IsNullOrWhiteSpace(channel)||
                string.IsNullOrWhiteSpace(profile)||channel.Length>128||profile.Length>128)
                throw new ArgumentException("Registry scope required.");
            if(commandCapacity<1||commandCapacity>MaximumCommands)throw new ArgumentOutOfRangeException(nameof(commandCapacity));
            ChannelId=channel;ProfileId=profile;this.catalog=catalog??throw new ArgumentNullException(nameof(catalog));
            DatabaseFiles=databaseFiles;
            this.commandCapacity=commandCapacity;
            registration=new AudienceRegistrationQueue(channel,capacity,batchSize);
            status=Snapshot(RegistryWorkerPhase.Opening,null);
            Completion=Task.Factory.StartNew(()=>Run(openJournal,seed),CancellationToken.None,
                TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }

        public static RegistryCoordinator Start(string trustedPath,string channelId,string profileId,
            ServiceRoleCatalog catalog,int capacity=2048,int batchSize=64,int commandCapacity=128,int? deterministicSeed=null)
        {
            if(string.IsNullOrWhiteSpace(trustedPath))throw new ArgumentException("Registry path required.",nameof(trustedPath));
            return new RegistryCoordinator(()=>PersonnelJournal.Open(trustedPath,channelId,profileId),
                channelId,profileId,catalog,capacity,batchSize,commandCapacity,
                deterministicSeed??Guid.NewGuid().GetHashCode());
        }

        public static RegistryCoordinator StartForProfile(PersonnelDatabaseFiles files,ServiceRoleCatalog catalog,
            string legacyJournalPath=null,int capacity=2048,int batchSize=64,int commandCapacity=128,int? deterministicSeed=null)
        {
            if(files==null)throw new ArgumentNullException(nameof(files));
            return new RegistryCoordinator(()=>files.OpenPersonnel(legacyJournalPath),files.ChannelId,files.ProfileId,
                catalog,capacity,batchSize,commandCapacity,deterministicSeed??Guid.NewGuid().GetHashCode(),files);
        }

        public RegistrationAdmission TryRegister(PersonnelEntry candidate)
        {
            lock(gate)
            {
                if(!accepting)return RegistrationAdmission.Closed;
                // Registration metadata cannot carry arbitrary role payloads.
                if(candidate!=null&&candidate.ServiceRoleId!=null&&candidate.ServiceRoleId.Length>128)
                    return RegistrationAdmission.Rejected;
                var result=registration.TryEnqueue(candidate);
                if(result==RegistrationAdmission.Queued)
                {
                    peakRegistration=Math.Max(peakRegistration,registration.Progress().Pending);
                    Monitor.Pulse(gate);
                }
                return result;
            }
        }

        // Fast conservative selection gate while the authoritative journal
        // processes a restriction and before the next HR snapshot is published.
        public ParticipationMode ParticipationFor(string viewerId)
        {
            lock(gate)
            {
                if(!accepting||string.IsNullOrWhiteSpace(viewerId)||pendingRetirement.ContainsKey(viewerId))
                    return ParticipationMode.Retired;
                var index=ReadIndex;
                if(index==null)return ParticipationMode.Retired;
                var mode=index.ParticipationFor(viewerId);
                if(mode==ParticipationMode.Retired)return mode;
                return pendingCrewOnly.ContainsKey(viewerId)?ParticipationMode.CrewOnly:mode;
            }
        }

        private void TrackRestriction(PreferenceCommand command,int delta)
        {
            if(command==null)return;
            Dictionary<string,int> map=null;
            if(command.Action==PreferenceAction.RetireAll||command.Action==PreferenceAction.Retire)
                map=pendingRetirement;
            else if(command.Action==PreferenceAction.CrewOnly||command.Action==PreferenceAction.DisallowTactical)
                map=pendingCrewOnly;
            if(map==null)return;
            int previous;
            map.TryGetValue(command.ViewerId,out previous);
            int next=previous+delta;
            if(next<=0)map.Remove(command.ViewerId);else map[command.ViewerId]=next;
        }

        private bool ValidFreeCommand(PreferenceCommand command)
        {
            if(command==null||command.ChannelId!=ChannelId||command.ProfileId!=ProfileId||
                string.IsNullOrWhiteSpace(command.ViewerId)||command.ViewerId.Length>128||
                string.IsNullOrWhiteSpace(command.OperationId)||command.OperationId.Length>128||
                command.ExpectedRevision==long.MaxValue||
                !Enum.IsDefined(typeof(PreferenceAction),command.Action)||
                command.Action==PreferenceAction.VerifiedTransfer||command.Provider!=null||
                command.ProviderReceiptId!=null||command.QuotedCredits!=0||command.VerifiedCredits!=0)
                return false;
            if(command.IsParticipationControl)
            {
                if(command.ExpectedRevision!=0||command.ViewerId.StartsWith(OfflineNames.IdPrefix,StringComparison.OrdinalIgnoreCase))return false;
            }
            else if(command.ExpectedRevision<1)return false;
            return command.Action==PreferenceAction.SetOfflineRole
                ? !string.IsNullOrWhiteSpace(command.RoleId)&&command.RoleId.Length<=128
                : command.RoleId==null;
        }

        // Explicit local preference commands for already committed personnel.
        // Paid commands are deliberately disabled pending a durable provider
        // coordinator. Caller retains/retries the same operation on Full/failure.
        public CommandAdmission TrySubmit(PreferenceCommand command,out RegistryCommandTicket ticket)
        {
            ticket=null;
            lock(gate)
            {
                if(!accepting)return CommandAdmission.Closed;
                if(!ValidFreeCommand(command))return CommandAdmission.Rejected;
                RegistryCommandTicket existing;
                if(activeCommands.TryGetValue(command.OperationId,out existing))
                {
                    if(existing.Command==null||!existing.Command.Same(command))return CommandAdmission.Conflict;
                    ticket=existing;return CommandAdmission.Coalesced;
                }
                if(activeCommands.Count>=commandCapacity){commandBackpressure++;return CommandAdmission.Full;}
                ticket=new RegistryCommandTicket(command);
                activeCommands.Add(command.OperationId,ticket);
                TrackRestriction(command,1);
                commands.Enqueue(ticket);
                peakCommands=Math.Max(peakCommands,activeCommands.Count);
                Monitor.Pulse(gate);
                return CommandAdmission.Queued;
            }
        }

        // Explicit, already-authorized enlistment shares control-lane capacity.
        // Journal upsert is idempotent by identity; it never revives a retired row.
        public CommandAdmission TryEnlist(string operationId,PersonnelEntry person,out RegistryCommandTicket ticket)
        {
            ticket=null;
            lock(gate)
            {
                if(!accepting)return CommandAdmission.Closed;
                if(string.IsNullOrWhiteSpace(operationId)||operationId.Length>128||person==null||
                    person.ChannelId!=ChannelId||!person.Eligible||person.ServiceRoleId!=null||
                    person.ViewerId.Length>128||person.Alias.Length>OfflineNames.MaximumAliasLength)
                    return CommandAdmission.Rejected;
                RegistryCommandTicket existing;
                if(activeCommands.TryGetValue(operationId,out existing))
                {
                    var prior=existing.Enrollment;
                    if(prior==null||prior.ViewerId!=person.ViewerId||prior.Source!=person.Source||
                        prior.Alias!=person.Alias||prior.TacticalAllowed!=person.TacticalAllowed)
                        return CommandAdmission.Conflict;
                    ticket=existing;return CommandAdmission.Coalesced;
                }
                if(activeCommands.Count>=commandCapacity){commandBackpressure++;return CommandAdmission.Full;}
                ticket=new RegistryCommandTicket(operationId,person);
                activeCommands.Add(operationId,ticket);commands.Enqueue(ticket);
                peakCommands=Math.Max(peakCommands,activeCommands.Count);Monitor.Pulse(gate);
                return CommandAdmission.Queued;
            }
        }

        // Pausing routine registration does not pause control/consent commands.
        // In-flight batch may finish. No dropping admitted work on resume.
        public bool SetRegistrationPaused(bool value)
        {
            lock(gate)
            {
                if(!accepting)return false;
                paused=value;
                Monitor.Pulse(gate);
                return true;
            }
        }

        // Request an orderly stop without waiting on the caller thread. Unpause
        // and drain accepted work. Reject new submissions immediately.
        public void RequestStop()
        {
            lock(gate)
            {
                if(!accepting)return;
                accepting=false;paused=false;
                registration.SealSource();
                Monitor.Pulse(gate);
            }
        }

        private RegistryWorkerStatus Snapshot(RegistryWorkerPhase phase,string error)
            => new RegistryWorkerStatus(phase,paused,registration.Progress(),activeCommands.Count,
                commandsCompleted,commandBackpressure,peakRegistration,peakCommands,committedRevision,error);

        private void Publish(RegistryWorkerPhase phase,string error=null,bool force=false)
        {
            long now=clock.ElapsedMilliseconds;
            if(!force&&now-lastStatus<250)return;
            RegistryWorkerStatus next;
            lock(gate)next=Snapshot(phase,error);
            Volatile.Write(ref status,next);lastStatus=now;
        }

        private void PublishIndex(PersonnelJournal journal,bool force=false)
        {
            var previous=ReadIndex;
            if(previous!=null&&previous.JournalRevision==journal.Revision)return;
            if(!force&&previous!=null&&previous.Count>0&&clock.ElapsedMilliseconds-lastIndex<1000)return;
            var index=journal.CreateReadIndex(catalog);
            Volatile.Write(ref readIndex,index);
            lastIndex=clock.ElapsedMilliseconds;
        }

        private RegistryWorkerPhase Run(Func<PersonnelJournal> openJournal,int seed)
        {
            clock.Start();
            string error="registry-open";
            try
            {
                using(var journal=openJournal())
                {
                    committedRevision=journal.Revision;
                    error="registry-index";
                    PublishIndex(journal,true);
                    Publish(RegistryWorkerPhase.Running,force:true);
                    ready.TrySetResult(RegistryWorkerPhase.Running);
                    var random=new Random(seed);
                    int consecutiveCommands=0;
                    while(true)
                    {
                        RegistrationBatch batch=null;
                        RegistryCommandTicket command=null;
                        RegistryWorkerPhase phase;
                        lock(gate)
                        {
                            phase=accepting?RegistryWorkerPhase.Running:RegistryWorkerPhase.Draining;
                            bool hasRegistration=!paused&&registration.Progress().Pending>0;
                            if(commands.Count>0&&(!hasRegistration||consecutiveCommands<CommandBurstLimit))
                            {
                                command=commands.Dequeue();inFlight=command;
                                // Saturate to avoid overflow in a long-lived session.
                                consecutiveCommands=Math.Min(CommandBurstLimit,consecutiveCommands+1);
                            }
                            else if(hasRegistration)
                            {
                                batch=registration.TakeBatch();consecutiveCommands=0;
                                if(batch==null)throw new InvalidOperationException("Unexpected outstanding registration batch.");
                            }
                            else if(!accepting)break;
                            else Monitor.Wait(gate,250);
                        }
                        if(command!=null)
                        {
                            error="preference-write";
                            command.Publish(new RegistryCommandResult(CommandPhase.Executing));
                            RegistryCommandResult result;
                            if(command.Enrollment!=null)
                            {
                                var enrollment=journal.ApplyBatch(new[]{command.Enrollment},catalog,random)[0];
                                result=new RegistryCommandResult(CommandPhase.Completed,current:journal.FindPreference(command.Enrollment.ViewerId),enrollmentOutcome:enrollment);
                            }
                            else
                            {
                                var preference=journal.ApplyPreference(command.Command,catalog);
                                result=new RegistryCommandResult(CommandPhase.Completed,preference,journal.FindPreference(command.Command.ViewerId));
                            }
                            committedRevision=journal.Revision;
                            // Publish restrictive/restore decisions before clearing
                            // pending protection. Explicit commands are bounded;
                            // index rebuilds remain on the worker, never on ingress.
                            if(command.Command!=null&&
                                (command.Command.IsParticipationControl||
                                 command.Command.Action==PreferenceAction.Retire||
                                 command.Command.Action==PreferenceAction.Reenlist||
                                 command.Command.Action==PreferenceAction.DisallowTactical||
                                 command.Command.Action==PreferenceAction.AllowTactical))
                            {
                                error="registry-index";
                                PublishIndex(journal,true);
                            }
                            lock(gate)
                            {
                                TrackRestriction(command.Command,-1);
                                command.Publish(result);
                                activeCommands.Remove(command.OperationId);
                                inFlight=null;commandsCompleted++;
                            }
                        }
                        else if(batch!=null)
                        {
                            error="registration-write";
                            var outcomes=journal.ApplyBatch(batch.Candidates,catalog,random);
                            committedRevision=journal.Revision;
                            lock(gate)
                                if(!registration.Acknowledge(batch,outcomes))
                                    throw new InvalidOperationException("Registration acknowledgement failed.");
                        }
                        error="registry-index";
                        PublishIndex(journal);
                        Publish(phase);
                    }
                    error="registry-index";
                    PublishIndex(journal,true);
                    error="registry-close";
                }
                Publish(RegistryWorkerPhase.Stopped,force:true);
                return RegistryWorkerPhase.Stopped;
            }
            catch(Exception)
            {
                // An executing command may have reached disk. Never silently
                // retry it; reopen and reconcile using the same operation ID.
                lock(gate)
                {
                    accepting=false;paused=false;
                    if(inFlight!=null&&!inFlight.Result.Terminal)
                        inFlight.Publish(new RegistryCommandResult(CommandPhase.Uncertain));
                    foreach(var ticket in commands)
                        ticket.Publish(new RegistryCommandResult(CommandPhase.NotExecuted));
                    commands.Clear();activeCommands.Clear();pendingRetirement.Clear();pendingCrewOnly.Clear();inFlight=null;
                    registration.SealSource();
                }
                Publish(RegistryWorkerPhase.Failed,error,true);
                ready.TrySetResult(RegistryWorkerPhase.Failed);
                return RegistryWorkerPhase.Failed;
            }
        }
    }
}
