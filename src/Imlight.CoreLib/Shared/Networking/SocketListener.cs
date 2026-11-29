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
 * SOCKET LISTENER
 * ========================================================================
 * 
 * PURPOSE:
 * Manages socket-level packet receiving, frame reassembly and decoding, and
 * rate-limiting for network sessions using a token bucket algorithm.
 * 
 * USAGE EXAMPLE:
 * // Socket listener is typically created by SessionActor
 * // Handles network packet reception and processing
 * 
 * NOTE:
 * - Implements token bucket rate limiting
 * - One socket read can hold several frames or part of one; MessageStreamDecoder keeps the tail
 * 
 * TODO:
 * - Hardcoded suppressed packets list, consider making it configurable
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/15/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using Akka.Actor;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Shared.Networking;

internal sealed class SocketListener : ReceiveActor, IDisposable {

    private const int MaxPendingBytes = 64 * 1024;
    private const int MaxFramesPerRead = 1024;
    private const int HexPreviewBytes = 8;

    // Live clients send up to ~220 messages in 10 s on zone entry.
    private const int DefaultTokenBucketMax = 1000;
    private const int DefaultTokenBucketPerSecond = 200;
    private const byte DefaultTokenBucketFailedAcquisitionLimit = 5;

    private readonly int _bufferSize = ConfigurationManager.Settings["Advanced.SessionActorBufferSize"].AsInt();
    private readonly bool _closeOnSocketException = ConfigurationManager.Settings["Advanced.SessionActorCloseOnException"].AsBool();
    private readonly int _tokenBucketMax = ConfigurationManager.GetValue("Advanced.SessionTokenBucketMax", DefaultTokenBucketMax);
    private readonly int _tokenBucketPerSecond = ConfigurationManager.GetValue("Advanced.SessionTokenBucketPerSecond", DefaultTokenBucketPerSecond);
    private readonly byte _tokenBucketFailedAcquisitionLimit = ConfigurationManager.GetValue("Advanced.SessionTokenBucketFailedAcquisitionLimit", DefaultTokenBucketFailedAcquisitionLimit);
    private readonly IActorRef _sessionActorRef;
    private readonly Socket _socket;
    private readonly ushort _sessionid;
    private readonly TokenBucket _tokenBucket;
    private readonly MessageStreamDecoder _decoder;
    private readonly List<Type> _suppressedPackets = [
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE),
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVESTATE),
            typeof(GAME_5_PROTOCOL.MSG_SERVERMOVE),
            typeof(GAME_5_PROTOCOL.MSG_NEWOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_REMOVEOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_MOVESTATE),
            typeof(LOGIN_7_PROTOCOL.MSG_LOGIN_NOT_AFK),
            typeof(ControlMessageProtocol.KeepAlive),
            typeof(ControlMessageProtocol.KeepAliveResponse)
        ];
    private bool _isDisposed;
    // How long the bucket must stay empty before a flood closes the session.
    private static readonly TimeSpan SustainedFloodTime = TimeSpan.FromSeconds(10);
    private DateTime? _floodSince;
    private readonly Dictionary<string, int> _droppedByType = [];
    // Copies of one "where can I get this item" question in a burst (RepeatRequestFilter).
    private readonly RepeatRequestFilter _itemInfoRepeats = new();
    private DateTime _itemInfoRepeatsLoggedUtc = DateTime.MinValue;
    private static readonly TimeSpan RepeatLogEvery = TimeSpan.FromSeconds(5);

    private string DescribeDropped()
        => string.Join(", ", _droppedByType.OrderByDescending(pair => pair.Value).Take(6).Select(pair => $"{pair.Key} x{pair.Value}"));

    private sealed class SocketReadCompleted {
        public byte[] Buffer;
        public int ByteCount;
    }

    private sealed class SocketReadFailed {
        public Exception Error;
    }

    // ctor
    public SocketListener(IActorRef sessionActor, Socket socket, ushort sessionid) {
        this._sessionActorRef = sessionActor;
        this._socket = socket;
        this._sessionid = sessionid;
        this._tokenBucket = new TokenBucket(_tokenBucketMax, _tokenBucketPerSecond);
        this._decoder = new MessageStreamDecoder(OnDecodeFailure);

        Receive<string>(x => x == "Close", x => Dispose());
        Receive<SocketReadCompleted>(OnSocketReadCompleted);
        Receive<SocketReadFailed>(OnSocketReadFailed);

        StartReceive();
    }

    public void Dispose() => Dispose(null);

    /// <summary>Closes the session; <paramref name="cause"/> says why for the disconnect line (DisconnectLog).</summary>
    private void Dispose(string cause) {
        if (_isDisposed) {
            return;
        }

        _isDisposed = true;
        _sessionActorRef.Ask(cause is null ? "Close" : new SessionActor.CloseBecause(cause));

        _socket?.Close();
        _socket?.Dispose();
    }

    protected override void PostStop() {
        Dispose();
        base.PostStop();
    }

    private void StartReceive() {
        if (_isDisposed) {
            return;
        }

        // The sender shares this socket and may have closed it already.
        if (_socket.SafeHandle.IsClosed) {
            Dispose();

            return;
        }

        var buffer = new byte[_bufferSize];
        try {
            _socket.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None)
                .ContinueWith(t => {
                    if (t.IsFaulted) {
                        return (object) new SocketReadFailed {
                            Error = t.Exception?.InnerException ?? t.Exception!
                        };
                    }
                    return new SocketReadCompleted {
                        Buffer = buffer,
                        ByteCount = t.Result
                    };
                })
                .PipeTo(Self);
        }
        catch (ObjectDisposedException) {
            Dispose();
        }
    }

    private void OnSocketReadCompleted(SocketReadCompleted result) {
        ProcessReceivedData(result.Buffer, result.ByteCount);
    }

    private void OnSocketReadFailed(SocketReadFailed result) {
        if (_isDisposed) {
            return;
        }

        if (_closeOnSocketException) {
            Logger.Error("SessionActor {Id} receive operation failed: {Message}",
                Logger.Args(_sessionid, result.Error.Message));
            Dispose(DisconnectLog.ForSocketError(result.Error));
            return;
        }

        StartReceive();
    }

    private void ProcessReceivedData(byte[] buffer, int bytesReceived) {
        try {
            if (bytesReceived <= 0) {
                // If the bytes transferred is 0, the game closed its end of the connection.
                this.Dispose(DisconnectLog.PlayerSide("the game closed the connection (the player closed the game, or the game " +
                    "gave up on the server)"));
                
                return;
            }

            var packets = WithoutRepeats(GetPacketsFromBuffer(buffer, bytesReceived));
            if (packets.Count > MaxFramesPerRead || _decoder.PendingBytes > MaxPendingBytes) {
                Logger.Warning("SessionActor {SessionId} exceeded the receive limits: {FrameCount} frames, {PendingBytes} pending bytes.",
                    Logger.Args(_sessionid, packets.Count, _decoder.PendingBytes));
                this.Dispose(DisconnectLog.ServerSide("the server closed it: the game sent more at once than the server takes"));

                return;
            }

            foreach (var packet in packets) {
                if (IsCriticalPacket(packet) || IsMovePacket(packet)) {
                    _tokenBucket.Spend();
                } else if (packet is GAME_5_PROTOCOL.MSG_REQASKSERVER) {
                    // The game asks dozens of these at once on entering some areas (about 50 in Unicorn Way) and waits
                    // for each answer. Counted, they emptied the bucket for up to 8 s and lost everything else too.
                } else if (!_tokenBucket.TryAcquire()) {
                    // The rate limit was reached. A short burst only loses the extra messages: Niduus's game was
                    // disconnected a second or two after most logins (9 times on 2026-10-22, once in the middle of
                    // a battle he had just come back into) because 5 messages in a row found the bucket empty.
                    // Only a flood that keeps the bucket empty for a while closes the session.
                    var now = DateTime.UtcNow;
                    _floodSince ??= now;
                    var typeName = packet.GetType().Name;
                    _droppedByType[typeName] = _droppedByType.GetValueOrDefault(typeName) + 1;
                    if (_droppedByType.Values.Sum() == 1) {
                        Logger.Warning("SessionActor {SessionId} is sending faster than the rate limit; dropping messages (first: {MessageName}).",
                            Logger.Args(_sessionid, typeName));
                    }

                    var failedAcquisitionCount = _tokenBucket.GetFailedAcquisitionCount();
                    if (failedAcquisitionCount >= _tokenBucketFailedAcquisitionLimit && now - _floodSince.Value >= SustainedFloodTime) {
                        Logger.Warning("SessionActor {SessionId} failed to acquire token {FailedAcquisitionCount} times in a row after {Seconds:0} s of flooding; closing it. Dropped: {Dropped}.",
                            Logger.Args(_sessionid, failedAcquisitionCount, (now - _floodSince.Value).TotalSeconds, DescribeDropped()));

                        // The session has exceeded the failed acquisition limit. We'll dispose of the session.
                        this.Dispose(DisconnectLog.ServerSide("the server closed it: the game kept sending faster than the rate limit " +
                            "for 10 s ([Advanced] SessionTokenBucket settings)"));

                        return;
                    }

                    // Whole messages are dropped, never raw bytes, so the framing stays intact.
                    continue;
                } else if (_floodSince is not null && _tokenBucket.AvailableTokens >= _tokenBucketMax / 4) {
                    // The burst is over: say what was dropped, so the cause can be found.
                    Logger.Warning("SessionActor {SessionId} is back under the rate limit after {Seconds:0.0} s. Dropped: {Dropped}.",
                        Logger.Args(_sessionid, (DateTime.UtcNow - _floodSince.Value).TotalSeconds, DescribeDropped()));
                    _floodSince = null;
                    _droppedByType.Clear();
                }

                LogReceivedPacket(packet);

                var msgPacket = new SERVER_100_PROTOCOL.MSG_RECEIVEDPACKET { Packet = packet };
                _sessionActorRef.Tell(msgPacket);
            }

        }
        catch {
            this.Dispose();
        }
        finally {
            StartReceive();
        }
    }

    /// <summary>
    /// Lets go the copies of a "where can I get this item" question that the game sends in a burst when its button is
    /// clicked fast. They are not counted against the rate limit; the first of each burst is answered.
    /// </summary>
    private IReadOnlyList<IMessage> WithoutRepeats(IReadOnlyList<IMessage> packets) {
        if (!packets.Any(packet => packet is WIZARD2_53_PROTOCOL.MSG_GETITEMINFO)) {
            return packets;
        }

        var now = DateTime.UtcNow;
        var kept = new List<IMessage>(packets.Count);
        foreach (var packet in packets) {
            if (packet is WIZARD2_53_PROTOCOL.MSG_GETITEMINFO info && _itemInfoRepeats.IsRepeat(info.ItemID, now)) {
                continue;
            }

            kept.Add(packet);
        }

        if (_itemInfoRepeats.Swallowed > 0 && now - _itemInfoRepeatsLoggedUtc >= RepeatLogEvery) {
            _itemInfoRepeatsLoggedUtc = now;
            Logger.Information("SessionActor {SessionId}: the game repeated \"where can I get this item\" {Count} times in a burst (button clicked fast); answered once.",
                Logger.Args(_sessionid, _itemInfoRepeats.TakeSwallowed()));
        }

        return kept;
    }

    private IReadOnlyList<IMessage> GetPacketsFromBuffer(byte[] buffer, int bytesReceived) {
        var pendingBefore = _decoder.PendingBytes;
        var packets = _decoder.Feed(new ReadOnlySpan<byte>(buffer, 0, bytesReceived));

        if (_decoder.SkippedBytes > 0) {
            var firstBytes = Convert.ToHexString(buffer, 0, int.Min(HexPreviewBytes, bytesReceived));
            Logger.Warning("SessionActor {SessionId} skipped {SkippedBytes}B of unframed data ({ByteCount}B read, first bytes {FirstBytes}, pending before {PendingBytes}).",
                Logger.Args(_sessionid, _decoder.SkippedBytes, bytesReceived, firstBytes, pendingBefore));
        }

        LogRead(bytesReceived, pendingBefore, packets);

        return packets;
    }

    private void OnDecodeFailure(byte serviceId, byte messageId, Exception error) {
        Logger.Debug("SessionActor {SessionId} could not decode service {ServiceId} message {MessageId}: {ErrorType} {ErrorMessage}",
            Logger.Args(_sessionid, serviceId, messageId, error.GetType().Name, error.InnerException?.Message ?? error.Message));
    }

    private void LogRead(int bytesReceived, int pendingBefore, IReadOnlyList<IMessage> packets) {
        var firstName = packets.Count > 0 ? packets[0].GetType().Name : "none";
        Logger.Verbose("SessionActor {SessionId} read {ByteCount}B, frames {FrameCount}, pending {PendingBytes}, first {FirstName}",
            Logger.Args(_sessionid, bytesReceived, packets.Count, _decoder.PendingBytes, firstName));

        if ((packets.Count > 1 || pendingBefore > 0) && packets.Any(IsCriticalPacket)) {
            var names = string.Join(", ", packets.Select(GetScopedMessageName));
            Logger.Information("SessionActor {SessionId} coalesced critical read: {Names}", Logger.Args(_sessionid, names));
        }
    }

    private static bool IsCriticalPacket(IMessage packet)
        => packet is ControlMessageProtocol.SessionAccept
            or GAME_5_PROTOCOL.MSG_ATTACH
            or GAME_5_PROTOCOL.MSG_QUERY_LOGOUT
            or GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT
            or GAME_5_PROTOCOL.MSG_ZONETRANSFERACK
            or GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK
            or GAME_5_PROTOCOL.MSG_RETRYTELEPORT
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE
            or LOGIN_7_PROTOCOL.MSG_USER_VALIDATE
            or LOGIN_7_PROTOCOL.MSG_USER_AUTHEN_V3;

    // Counted but never dropped: a lost move made the wizard skip ahead on the other players' screens, and a lost deck card
    // or tutorial step changes the wizard for good.
    private static bool IsMovePacket(IMessage packet)
        => packet is GAME_5_PROTOCOL.MSG_CLIENTMOVE
            or GAME_5_PROTOCOL.MSG_CLIENTMOVESTATE
            or GAME_5_PROTOCOL.MSG_JUMP
            // A new wizard who skips the tutorial gets a burst of these from the game.
            or WIZARD_12_PROTOCOL.MSG_ADDSPELLTODECK
            or GAME_5_PROTOCOL.MSG_SERVERTUTORIALCOMMAND;

    private static string GetScopedMessageName(IMessage packet)
        => packet
            .GetType()
            .ToString()
            .Split('.')[^1]
            .Replace('+', '.');

    private void LogReceivedPacket(IMessage packet) {
        if (!_suppressedPackets.Contains(packet.GetType())) {
            Logger.Verbose("SessionActor {SessionId} received KiNP packet {ScopedMessageName}",
                Logger.Args(_sessionid, GetScopedMessageName(packet)));
        }
    }

}
