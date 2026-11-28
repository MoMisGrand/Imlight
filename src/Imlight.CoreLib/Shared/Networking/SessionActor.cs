/*
 * Imlight
 * Copyright (C) 2025 Revive101
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
 *
 * ========================================================================
 * SESSION ACTOR
 * ========================================================================
 * 
 * PURPOSE:
 * Manages a network session lifecycle, handling socket connections, 
 * message routing, and inter-service communication in a distributed 
 * actor-based networking system.
 * 
 * USAGE EXAMPLE:
 * // Session actor is typically created and managed by server infrastructure
 * // Handles message dispatching, service initialization, and session management
 * 
 * NOTE:
 * - Core component of distributed network communication
 * - Manages socket listeners, message services, and session state
 * - Supports dynamic service loading and message routing
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/20/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Services;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Shared.Networking;

/// <summary>
/// Represents a connected socket as a ReceiveActor.
/// </summary>
public sealed class SessionActor : ReceiveActor, IDisposable {

    private readonly byte _serviceRetryCount                 = ConfigurationManager.Settings["Advanced.SessionActorServiceRetryCount"].AsByte();
    private readonly byte _serviceTimeRangeRetryInSeconds    = ConfigurationManager.Settings["Advanced.SessionActorServiceRangeRetry"].AsByte();

    private static readonly TimeSpan s_clientCloseTimeout    = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_askTimeout            = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan s_serverAskTimeout      = TimeSpan.FromSeconds(60);

    public ushort SessionID                                  { get; }
    public uint OfferTime                                    { get; set; }
    public uint OfferMillisecondsIntoSecond                  { get; set; }
    public IActorRef ActorRef                                { get; }
    public IActorRef ServerRef                               { get; }
    public bool SessionValid                                 { get; private set; }
    public bool IsInQueue                                    { get; private set; }
    public ushort QueuePosition                              { get; private set; }
    public IMessage CachedDequeueMessage                     { get; set; }
    public long Ping                                         { get; private set; }

    /// <summary>
    /// When set, every message the game sends this session is logged with all its fields, each line starting with
    /// this text. The HatchService sets it while the player is in the pet morph zone, where what the game sends is
    /// not known yet.
    /// </summary>
    public volatile string ClientMessageLogPrefix;

    public string Ip;
    public string RemoteIp;
    /// <summary>This computer's own address on the player's connection (the address they reached us at).</summary>
    public System.Net.IPAddress LocalIp;

    private readonly IActorRef _actorFactoryRef;
    private readonly Dictionary<IActorRef, MessageService> _services;
    private readonly Dictionary<Type, List<IActorRef>> _dispatchTable = [];
    private readonly Socket _socket;
    private readonly List<IMessage> _preInitMessages = new();
    private IActorRef _socketListenerRef;
    private IActorRef _socketSenderRef;
    private bool _isDisposed;
    private bool _stoppedByStrategy;
    private bool _isDeallocated;
    private ICancelable _clientCloseTimer;

    // Quest and NPC dialogs sent while the game is still on its loading screen are not shown there; the game shows
    // them later, often only when the player leaves the zone. They wait here until the game says it has loaded
    // (MSG_CLIENTZONED), or until the fallback when it never says so.
    private static readonly TimeSpan s_heldDialogFallback    = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_dialogAfterZoned      = TimeSpan.FromMilliseconds(500);
    private const string FLUSH_HELD_DIALOGS                  = "FlushHeldDialogs";
    private readonly List<(IMessage Message, IActorRef Sender)> _heldDialogs = [];
    private bool _clientZoned;
    private bool _heldDialogFlushScheduled;

    // Why the session ended, in plain words (DisconnectLog); the first cause noted wins.
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private string _endCause;

    /// <summary>
    /// Set when the server itself sends the game on (a zone change, the login screen handing it to the game server): the
    /// game closing this connection next is normal and is not listed as a disconnect.
    /// </summary>
    public volatile string ExpectedEnd;

    /// <summary>A close that says why (DisconnectLog), sent in place of "Close".</summary>
    public sealed record CloseBecause(string Cause);

    /// <summary>Notes why the session is ending, for the disconnect line. Only the first cause counts.</summary>
    public void NoteEndCause(string cause) => Interlocked.CompareExchange(ref _endCause, cause, null);

    // ctor
    public SessionActor(Socket socket, ushort sessionId, IActorRef server, IActorRef actorFactoryRef = null) {
        this._socket = socket;
        this.Ip = socket.RemoteEndPoint.ToString();
        this.RemoteIp = socket.RemoteEndPoint.ToString().Split(':')[0];
        this.LocalIp = (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address is { } localIp
            ? (localIp.IsIPv4MappedToIPv6 ? localIp.MapToIPv4() : localIp)
            : null;
        this.SessionID = sessionId;
        this._services = new Dictionary<IActorRef, MessageService>();
        this.ServerRef = server;

        if (actorFactoryRef != null) {
            this._actorFactoryRef = actorFactoryRef;
        }
        else {
            // Fallback for callers that don't provide the ref.
            var query = new SERVER_100_PROTOCOL.MSG_QUERYACTORFACTORY();
            this._actorFactoryRef = server.Ask<SERVER_100_PROTOCOL.MSG_ACTORFACTORYINFO>(query, s_askTimeout)
                .Result
                .Reference;
        }

        ActorRef = Context.Self;

        CreateSocketActors(socket);
        ConfigureReceivers();
    }

    /// <summary>
    /// A session with no socket: the Quest Team's pretend game (Game/QuestTeam). Everything the server sends this session
    /// goes to <paramref name="client"/> as the message itself, and the client sends its own messages back as
    /// MSG_RECEIVEDPACKET, so the server's own services run exactly as they do for a real game.
    /// </summary>
    public SessionActor(IActorRef client, ushort sessionId, IActorRef server, IActorRef actorFactoryRef) {
        this._socket = null;
        this.IsHeadless = true;
        // Not a network address on purpose: the Quest Team is never "the game on this PC" (the overlay, the quest guide
        // and the minimap go by that), and a transfer's fallback (kept by address) is never mixed up with a player's.
        this.Ip = $"questteam-{sessionId}";
        this.RemoteIp = $"questteam-{sessionId}";
        this.LocalIp = System.Net.IPAddress.Loopback;
        this.SessionID = sessionId;
        this._services = new Dictionary<IActorRef, MessageService>();
        this.ServerRef = server;
        this._actorFactoryRef = actorFactoryRef;
        ActorRef = Context.Self;

        _socketSenderRef = client;
        _headlessClient = client;
        Context.Watch(client);
        ConfigureReceivers();
        Receive<Terminated>(t => {
            if (t.ActorRef.Equals(_headlessClient)) {
                Dispose("the Quest Team's game closed");
            }
        });
    }

    /// <summary>Whether this is a Quest Team session (no socket, no real game behind it).</summary>
    public bool IsHeadless { get; }

    private readonly IActorRef _headlessClient;

    public static Props HeadlessProps(IActorRef client, ushort sessionId, IActorRef server, IActorRef actorFactoryRef)
        => Akka.Actor.Props.Create(() => new SessionActor(client, sessionId, server, actorFactoryRef))
            .WithDispatcher(SESSION_DISPATCHER);

    // Akka.NET ctor
    public static Props Props(Socket socket, ushort sessionId, IActorRef server, IActorRef actorFactoryRef = null)
        => Akka.Actor.Props.Create(() => new SessionActor(socket, sessionId, server, actorFactoryRef))
            .WithDispatcher(SESSION_DISPATCHER);

    /// <summary>
    /// The thread pool of the players' connections and their services (Director's AkkaConfiguration defines it).
    /// Zone loads after a start kept the default threads busy for minutes, so logins waited until the game gave up.
    /// </summary>
    public const string SESSION_DISPATCHER = "session-dispatcher";

    /// <summary>
    /// Places the session in the queue.
    /// </summary>
    /// <param name="pos"></param>
    public void PlaceInQueue(ushort pos) {
        IsInQueue = true;
        QueuePosition = pos;
    }

    /// <summary>
    /// Removes the session from the queue.
    /// </summary>
    public void Dequeue() {
        // Send the dequeue message to the socket.
        ActorRef.Tell(CachedDequeueMessage);
    }

    /// <summary>
    /// Enqueues the session to the server.
    /// </summary>
    /// <returns></returns>
    public SERVER_100_PROTOCOL.MSG_PLAYERENQUEUEDRSP EnqueueToServer() {
        var msg = new SERVER_100_PROTOCOL.MSG_PLAYERENQUEUED() {
            SessionActor = this
        };

        var rsp = ServerRef.Ask<SERVER_100_PROTOCOL.MSG_PLAYERENQUEUEDRSP>(msg, s_askTimeout)
            .Result;

        return rsp;
    }

    /// <summary>
    /// Enqueues the session to the server.
    /// </summary>
    /// <param name="serverRef"></param>
    /// <returns></returns>
    public IMessage EnqueueToServer(IActorRef serverRef) {
        var msg = new SERVER_100_PROTOCOL.MSG_PLAYERENQUEUED() {
            SessionActor = this
        };

        var rsp = serverRef.Ask<IMessage>(msg, s_askTimeout)
            .Result;

        return rsp;
    }

    /// <summary>
    /// Dispatches a <see cref="IServerMessage"/> to any service that can handle the message.
    /// </summary>
    /// <param name="msg"></param>
    private void HandleInternalTell(IServerMessage msg) {
        if (_dispatchTable.TryGetValue(msg.GetType(), out var handlers)) {
            var wasDispatched = false;
            foreach (var handler in handlers) {
                if (handler == Sender) {
                    continue;
                }
                handler.Forward(msg);
                wasDispatched = true;
            }

            if (!wasDispatched) {
                Unhandled(msg);
            }
            return;
        }

        Unhandled(msg);
    }

    /// <summary>
    /// Dispatches a <see cref="IServerMessage"/> to any service that can handle the message. Awaits a response
    /// with a timeout of 2 seconds.
    /// </summary>
    /// <param name="msg"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public T HandleInternalAsk<T>(IServerMessage msg, TimeSpan? timeout = null)
        where T : IServerMessage {
        if (_dispatchTable.TryGetValue(msg.GetType(), out var handlers)) {
            foreach (var handler in handlers) {
                if (handler == Sender) {
                    continue;
                }

                try {
                    return handler.Ask<T>(msg, timeout: timeout ?? s_askTimeout).Result;
                }
                catch (Exception ex) {
                    Logger.Error("SessionActor service attempted to ask another service with {0}, but the timeout " +
                              "was exceeded. {1}", Logger.Args(msg.GetType(), ex.Message));
                }
            }
        }

        Unhandled(msg);

        return default(T);
    }

    /// <summary>
    /// Sends a message to the server and awaits a response.
    /// </summary>
    /// <param name="msg"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="SessionFatalException"></exception>
    public T AskServer<T>(IServerMessage msg)
        where T : IServerMessage {
        if (ServerRef is not null) {
            return ServerRef.Ask<T>(msg, s_serverAskTimeout).Result;
        }

        throw new SessionFatalException($"SessionActor [{SessionID}] contained a null server reference!");
    }

    /// <summary>
    /// Gets the actor reference for the zone.
    /// </summary>
    /// <returns>The actor reference for the zone, or null if the zone service is not available.</returns>
    public IActorRef GetZoneActor() {
        // Check to see if we have a ZoneService.
        var zoneService = _services.FirstOrDefault(x => x.Value is ZoneService);
        if (zoneService.Key is null) {
            return null;
        }

        return ((ZoneService)zoneService.Value).ZoneActor;
    }

    /// <summary>
    /// Retrieves the associated account for the session actor.
    /// </summary>
    /// <returns>The associated account, or null if no account is found.</returns>
    public Account GetAssociatedAccount() {
        // Check to see if we have a LoginService.
        var accountService = _services.FirstOrDefault(x => x.Value is AccountService);
        if (accountService.Key is null) {
            return null;
        }

        return ((AccountService) accountService.Value).Account;
    }

    /// <summary>
    /// Disposes of the SessionActor.
    /// </summary>
    public void Dispose() => Dispose("shutdown");

    private void Dispose(string reason, bool waitForClientClose = false) {
        // Avoid duplicate Dispose calls.
        if (_isDisposed) {
            // A close that arrives while a logout waits for the client (a kick, a shutdown, the socket closing)
            // ends the session right away.
            StopWaitingForClientClose(reason);

            return;
        }

        Logger.Debug("SessionActor {Id} disposing, reason={Reason}.", Logger.Args(SessionID, reason));
        _isDisposed = true;
        // Before the services let go of the player, so the line can name them.
        DisconnectLog.SessionEnded(this, _endCause, reason, _startedUtc);

        // Don't preemptively close the socket; the client disconnects itself
        // after receiving the final message (e.g. MSG_CHARACTERSELECTED).
        // Closing it here races with any pending SocketSender messages.

        // Dispose services.
        SendPreDisposeToServices();
        SendDisposeToServices();

        Sender.Tell("DoneDisposing");

        if (waitForClientClose) {
            // The client closes its end after the logout echo. The timer only covers a client that never does.
            Logger.Debug("SessionActor {Id} waiting up to {Seconds}s for the client to close.",
                Logger.Args(SessionID, s_clientCloseTimeout.TotalSeconds));
            _clientCloseTimer = Context.System.Scheduler.ScheduleTellOnceCancelable(s_clientCloseTimeout, Self, "ClientCloseTimeout", Self);

            return;
        }

        // Dispose self.
        ActorRef.Tell(PoisonPill.Instance);
    }

    private void StopWaitingForClientClose(string reason) {
        // Also reached from other threads through the public Dispose, so only the actor reference is used.
        var timer = Interlocked.Exchange(ref _clientCloseTimer, null);
        if (timer is null) {
            return;
        }

        timer.Cancel();

        Logger.Debug("SessionActor {Id} closing after logout, reason={Reason}.", Logger.Args(SessionID, reason));
        ActorRef.Tell(PoisonPill.Instance);
    }

    protected override SupervisorStrategy SupervisorStrategy() =>
        // Recall that child actors of the SessionActor are the message services.
        new AllForOneStrategy(
            maxNrOfRetries: _serviceRetryCount,
            withinTimeRange: TimeSpan.FromSeconds(_serviceTimeRangeRetryInSeconds),
            localOnlyDecider: ex => {
                switch (ex) {
                    case ServiceRetryException tex: {
                            Logger.Error("SessionActor {Sid} service {Class} L:{LineNumber} threw restart exception: " +
                                      "{Message}", Logger.Args(SessionID, tex.CallingClass, tex.LineNumber, tex.Message));
                            return Directive.Restart;
                        }
                    case SessionFatalException tex: {
                            Logger.Error("SessionActor {Sid} service {Class} L:{LineNumber} threw fatal exception: " +
                                      "{Message}", Logger.Args(SessionID, tex.CallingClass, tex.LineNumber, tex.Message));
                            _stoppedByStrategy = true;
                            return Directive.Stop;
                        }
                    default:
                        Logger.Error("SessionActor {Sid} service {Class} L:{LineNumber} threw unknown exception: " +
                                     "{Message}. Exception details: {Exception}. Inner exception: {InnerException}",
                                     Logger.Args(SessionID, ex.TargetSite?.DeclaringType, ex.TargetSite?.Name, ex.Message, ex, ex.InnerException));
                        return Directive.Resume;
                }
            }
        );

    protected override void PostStop() {
        Imlight.CoreLib.Game.Zone.Core.ClientCopies.Forget(Self);

        // The server frees the session id on this message, so it goes out only once the actor is gone.
        if (!_isDeallocated) {
            _isDeallocated = true;

            ServerRef.Tell(new SERVER_100_PROTOCOL.MSG_DEALLOCATESOCKET() {
                Id = SessionID,
                Socket = this._socket,
                Ip = this.RemoteIp
            });
        }

        base.PostStop();
    }

    protected override void PreStart() {
        // Ask the ActorFactory for this actor's message services.
        var msg = new SERVICE_101_PROTOCOL.MSG_QUERYUNLOADEDSERVICES();
        var services = _actorFactoryRef
            .Ask<SERVICE_101_PROTOCOL.MSG_SERVICESLIST>(msg, s_askTimeout)
            .Result
            .Services;

        SetServices(services);

        base.PreStart();
    }

    protected override void Unhandled(object message) {
        // Bump this up to warning on release builds.
        Logger.Verbose("SessionActor {Id} received unhandled message of type {Type}.",
            Logger.Args(SessionID, message.GetType()));
    }

    private void ConfigureReceivers() {
        // Specific message handlers.
        Receive<string>(x => x == "Close", x => Dispose(GetCloseReason()));
        Receive<CloseBecause>(x => {
            NoteEndCause(x.Cause);
            Dispose(GetCloseReason());
        });
        Receive<string>(x => x == "CloseAfterClient", x => {
            NoteEndCause(DisconnectLog.Normal("the player logged out or quit the game"));
            Dispose("client logout", waitForClientClose: true);
        });
        Receive<string>(x => x == "ClientCloseTimeout", x => StopWaitingForClientClose("client did not close"));
        Receive<string>(x => x == "Identify", x => Sender.Tell(this));
        Receive<string>(x => x == FLUSH_HELD_DIALOGS, _ => FlushHeldDialogs());
        Receive<SERVICE_101_PROTOCOL.MSG_GETALLSERVICES>(InitializeActiveSession);
        Receive<SERVER_100_PROTOCOL.MSG_PING>(x => this.Ping = x.Ping);
        Receive<Exception>(ReceiveException);
        Receive<SERVER_100_PROTOCOL.MSG_RECEIVEDPACKET>(x => HandlePacket(x.Packet));

        // Generic message handlers.
        Receive<IServerMessage>(HandleInternalTell);
        Receive<IMessage>(SendToSocket);
    }

    private void CreateSocketActors(Socket socket) {
        // Create the socket receiver actor.
        var props = Akka.Actor.Props.Create(() => new SocketListener(Self, socket, SessionID)).WithDispatcher(SESSION_DISPATCHER);
        _socketListenerRef = Context.ActorOf(props, $"SocketListener-{SessionID}");

        // Create the socket sender actor.
        var senderProps = Akka.Actor.Props.Create(() => new SocketSender(Self, socket, SessionID)).WithDispatcher(SESSION_DISPATCHER);
        _socketSenderRef = Context.ActorOf(senderProps, $"SocketSender-{SessionID}");
    }

    // Removals of objects the game builds from the zone file it is about to load: sent once it is told to load it.
    private readonly List<(IMessage Message, IActorRef Sender)> _heldClientCopyRemovals = [];

    // Notes which of the objects the game builds from its zone file it still has (ClientCopies). A removal of one of the
    // zone it is about to load waits for MSG_LOGINCOMPLETE, or the game would build it after being told to remove it.
    private bool TrackClientCopies(IMessage message) {
        switch (message) {
            case GAME_5_PROTOCOL.MSG_LOGINCOMPLETE login:
                Imlight.CoreLib.Game.Zone.Core.ClientCopies.ZoneLoaded(Self, login.DynamicZoneID);
                _socketSenderRef.Forward(message);
                ReleaseClientCopyRemovals();

                return true;
            case GAME_5_PROTOCOL.MSG_REMOVEOBJECT remove:
                return HoldOrNoteRemoval(message, remove.GameObjectID);
            case GAME_5_PROTOCOL.MSG_DELETEOBJECT delete:
                return HoldOrNoteRemoval(message, delete.GameObjectID);
            default:
                return false;
        }
    }

    private bool HoldOrNoteRemoval(IMessage message, ulong id) {
        if (!Imlight.CoreLib.Game.Zone.Core.ClientBuiltObjects.IsClientBuiltId(id)) {
            return false;
        }

        if (!Imlight.CoreLib.Game.Zone.Core.ClientCopies.ZoneReady(Self, id)) {
            _heldClientCopyRemovals.Add((message, Sender));

            return true;
        }

        Imlight.CoreLib.Game.Zone.Core.ClientCopies.Removed(Self, id);

        return false;
    }

    private void ReleaseClientCopyRemovals() {
        if (_heldClientCopyRemovals.Count == 0) {
            return;
        }

        var held = _heldClientCopyRemovals.ToArray();
        _heldClientCopyRemovals.Clear();
        foreach (var (message, sender) in held) {
            var id = message switch {
                GAME_5_PROTOCOL.MSG_REMOVEOBJECT remove => remove.GameObjectID,
                GAME_5_PROTOCOL.MSG_DELETEOBJECT delete => delete.GameObjectID,
                _ => 0UL,
            };
            // One of another zone (the player moved on before it was sent) has nothing to remove.
            if (!Imlight.CoreLib.Game.Zone.Core.ClientCopies.ZoneReady(Self, id)) {
                continue;
            }

            Imlight.CoreLib.Game.Zone.Core.ClientCopies.Removed(Self, id);
            _socketSenderRef.Tell(message, sender);
        }
    }

    private void SendToSocket(IMessage message) {
        if (TrackClientCopies(message)) {
            return;
        }

        if (HeldUntilZoned(message) && (!_clientZoned || _heldDialogs.Count > 0)) {
            _heldDialogs.Add((message, Sender));
            if (!_heldDialogFlushScheduled) {
                _heldDialogFlushScheduled = true;
                Context.System.Scheduler.ScheduleTellOnce(s_heldDialogFallback, Self, FLUSH_HELD_DIALOGS, Self);
            }

            return;
        }

        _socketSenderRef.Forward(message);
    }

    // Besides dialogs, a zone object's state change (a dynamod: a door opening, the Krokotopia flying ship setting off for
    // the Oasis) is lost on the loading screen too: the ride back sat at the dock until its trip timer sent the player
    // off. So is the start of a mini game's script: the player stood frozen in the mini game's empty room with no game
    // window (chest games Shock-a-Lock and Catch-a-Key). So is an object's "press X" (its options, and the leave-range
    // that clears them), now sent to a wizard who arrives next to it (the Krokotopia ship's skip sign). Messages keep
    // their order.
    private static bool HeldUntilZoned(IMessage message)
        => message is WIZARD_12_PROTOCOL.MSG_ACTORDIALOG or GAME_5_PROTOCOL.MSG_DYNAMODBEHAVIOR_UPDATEMODS
            or GAME_5_PROTOCOL.MSG_START_CLIENT_PROCESS or QUEST_MESSAGES_52_PROTOCOL.MSG_SENDNPCOPTIONS
            or GAME_5_PROTOCOL.MSG_LEAVESERVICERANGE;

    private void NoteClientZoned() {
        if (_clientZoned) {
            return;
        }

        _clientZoned = true;
        if (_heldDialogs.Count > 0) {
            // A moment for the game's HUD to come up after the loading screen.
            Context.System.Scheduler.ScheduleTellOnce(s_dialogAfterZoned, Self, FLUSH_HELD_DIALOGS, Self);
        }
    }

    private void FlushHeldDialogs() {
        _heldDialogFlushScheduled = false;
        if (_heldDialogs.Count == 0 || _isDisposed) {
            _heldDialogs.Clear();

            return;
        }

        if (!_clientZoned) {
            Logger.Information("SessionActor {0}: the game did not say it had loaded the zone; sending {1} held dialog(s) now.",
                Logger.Args(SessionID, _heldDialogs.Count));
            _clientZoned = true;
        }
        else {
            Logger.Information("SessionActor {0}: sending {1} dialog(s) held while the game loaded the zone.",
                Logger.Args(SessionID, _heldDialogs.Count));
        }

        foreach (var (message, sender) in _heldDialogs) {
            _socketSenderRef.Tell(message, sender);
        }
        _heldDialogs.Clear();
    }

    private void InitializeActiveSession(SERVICE_101_PROTOCOL.MSG_GETALLSERVICES message) {
        if (SessionValid) {
            Logger.Debug("SessionActor {Id} ignored a repeated session initialization.", Logger.Args(SessionID));

            return;
        }

        SessionValid = true;

        Logger.Debug("SessionActor {Id} initialized with all services.", Logger.Args(SessionID));

        foreach (var preInitMessage in _preInitMessages) {
            HandlePacket(preInitMessage);
        }
        _preInitMessages.Clear();
    }

    private void SetServices(List<Type> services) {
        // Create handshake services (ControlService) first. Their constructor sends the SessionOffer, the
        // first thing the client waits for on connect, so they must not queue behind the other services'
        // blocking identity Asks in this loop. See IHandshakeService.
        foreach (var service in services.OrderByDescending(t => typeof(IHandshakeService).IsAssignableFrom(t))) {
            var serviceName = $"{service}";
            var props = Akka.Actor.Props.Create(service, this).WithDispatcher(SESSION_DISPATCHER);
            var childRef = Context.ActorOf(props, serviceName);

            Logger.Verbose("New actor created for session {Id}: {Name}",
                Logger.Args(SessionID, serviceName));

            // We've created the service as a child actor. Problem is, we need to know the actual class
            // identity to use it later. To do that, we'll ask the actor to identify itself.
            var msg = new SERVICE_101_PROTOCOL.MSG_QUERYMESSAGESERVICEIDENTITY();
            var identity = childRef.Ask<SERVICE_101_PROTOCOL.MSG_MESSAGESERVICEIDENTITY>(msg, s_askTimeout)
                .Result
                .Service;
            _services.Add(childRef, identity);
        }

        FillDispatchTable();
    }

    // The handler table version the dispatch table was filled from (MessageHandlerTable.Version).
    private int _dispatchVersion;

    /// <summary>
    /// Which service gets which game message. Filled again after a live patch, so a handler the patch added is called
    /// in sessions that were already open.
    /// </summary>
    private void FillDispatchTable() {
        _dispatchVersion = MessageHandlerTable.Version;
        _dispatchTable.Clear();
        foreach (var (childRef, identity) in _services) {
            foreach (var msgType in identity.MessageHandlers.Keys) {
                if (!_dispatchTable.TryGetValue(msgType, out var list)) {
                    list = [];
                    _dispatchTable[msgType] = list;
                }
                list.Add(childRef);
            }
        }
    }

    private void ReceiveException(Exception ex) {
        NoteEndCause(DisconnectLog.ServerSide($"the server closed it after an error ({ex.Message}); the error lines just above say more"));
        Dispose("exception");
    }

    private string GetCloseReason() {
        if (_stoppedByStrategy) {
            NoteEndCause(DisconnectLog.ServerSide("the server closed it after a serious error in one of its services (the error lines just above say which)"));
            return "AllForOne";
        }

        // A close sent by a service names it (ClientService is a client logout); any other sender is a socket actor.
        return _services.TryGetValue(Sender, out var service)
            ? $"{service.GetType().Name} requested close"
            : "socket closed";
    }

    private void HandlePacket(IMessage packet) {
        if (_isDisposed) {
            Logger.Verbose("SessionActor {Id} dropped {MessageName}: the session is closing.",
                Logger.Args(SessionID, packet.GetType().Name));

            return;
        }

        // If the session still is not valid (the client hasn't completed the session handshake)
        // we'll cache all non-control messages for later processing.
        if (!SessionValid && packet.ServiceId != 0) {
            _preInitMessages.Add(packet);

            Logger.Verbose("SessionActor {Id} cached message {MessageName} for later processing.",
                Logger.Args(SessionID, packet.GetType().Name));
                
            return;
        }

        var logPrefix = ClientMessageLogPrefix;
        if (logPrefix is not null) {
            LogClientMessage(logPrefix, packet);
        }

        if (packet is GAME_5_PROTOCOL.MSG_ATTACH) {
            _clientZoned = false;
        }
        else if (packet is WIZARD2_53_PROTOCOL.MSG_CLIENTZONED) {
            NoteClientZoned();
        }

        if (_dispatchVersion != MessageHandlerTable.Version) {
            FillDispatchTable();
        }

        if (_dispatchTable.TryGetValue(packet.GetType(), out var handlers)) {
            foreach (var handler in handlers) {
                handler.Forward(packet);
            }
            return;
        }

        // Logged once per kind per session, so the log shows what the game asks for that the server can't do yet.
        if (_unhandledClientMessages.Add(packet.GetType())) {
            Logger.Information("SessionActor {0}: the game sent {1}, which the server does not handle yet.",
                Logger.Args(SessionID, packet.GetType().Name));
        }

        Unhandled(packet);
    }

    private readonly HashSet<Type> _unhandledClientMessages = [];

    private void LogClientMessage(string prefix, IMessage packet) {
        try {
            var fields = packet.GetType()
                .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                .Select(p => $"{p.Name}={DescribeField(p.GetValue(packet))}");
            Logger.Information("{0}: the game sent {1} (service {2}, order {3}) {4}.",
                Logger.Args(prefix, packet.GetType().Name, packet.ServiceId, packet.MessageOrder, string.Join(" ", fields)));
        }
        catch (Exception ex) {
            Logger.Information("{0}: the game sent {1}; its fields could not be read ({2}).",
                Logger.Args(prefix, packet.GetType().Name, ex.Message));
        }
    }

    // Text as text, anything else (a serialized object) as hex, so the log shows the bytes.
    private static string DescribeField(object value) {
        if (value is Imcodec.IO.ByteString text) {
            byte[] bytes = text;
            if (bytes is null || bytes.Length == 0) {
                return "\"\"";
            }

            if (bytes.All(b => b >= 0x20 && b < 0x7F)) {
                return $"\"{System.Text.Encoding.ASCII.GetString(bytes)}\"";
            }

            const int MAX_BYTES = 1024;
            var hex = Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, MAX_BYTES));

            return bytes.Length > MAX_BYTES ? $"{hex}...({bytes.Length} bytes)" : $"{hex} ({bytes.Length} bytes)";
        }

        return value?.ToString() ?? "null";
    }

    private void SendPreDisposeToServices() {
        // Iterate through each service and send them a pre-dispose message. This lets a service gracefully handle
        // the dispose in the case that it requires another service to still be active.
        var pendingReplies = new List<Task>();
        foreach (var (actorRef, type) in _services) {
            // If the service doesn't have a pre-dispose message handler, we'll just skip it.
            if (!type.MessageHandlers.ContainsKey(typeof(SERVICE_101_PROTOCOL.MSG_PREDISPOSE))) {
                continue;
            }

            pendingReplies.Add(actorRef.Ask(new SERVICE_101_PROTOCOL.MSG_PREDISPOSE(), timeout: TimeSpan.FromSeconds(2)));
        }

        // Await the replies under one shared deadline. This is a blocking call so the services dispose gracefully.
        try {
            Task.WaitAll(pendingReplies.ToArray(), 2000);
        }
        catch (AggregateException) {
            // A service that failed or timed out must not keep the others from being disposed.
        }
    }

    private void SendDisposeToServices() {
        // Iterate through our services and send them a dispose message.
        foreach (var (actorRef, type) in _services) {
            actorRef.Tell(new SERVICE_101_PROTOCOL.MSG_DISPOSE());
        }
    }
    
}
