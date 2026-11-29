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
 * SOCKET SENDER
 * ========================================================================
 * 
 * PURPOSE:
 * Manages socket-level packet sending for network sessions, 
 * handling message encoding and transmission with error handling.
 * 
 * USAGE EXAMPLE:
 * // Socket sender is typically created by SessionActor
 * // Handles outgoing network packet transmission
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/09/2026
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using Akka.Actor;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;

namespace Imlight.CoreLib.Shared.Networking;

internal sealed class SocketSender : ReceiveActor, IDisposable {
    
    private readonly IActorRef _sessionActorRef;
    private readonly Socket _socket;
    private readonly ushort _sessionid;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly List<Type> _suppressedPackets = new() {
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE),
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVESTATE),
            typeof(GAME_5_PROTOCOL.MSG_SERVERMOVE),
            typeof(GAME_5_PROTOCOL.MSG_NEWOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_REMOVEOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_MOVESTATE),
            typeof(LOGIN_7_PROTOCOL.MSG_LOGIN_NOT_AFK),
            typeof(ControlMessageProtocol.KeepAlive),
            typeof(ControlMessageProtocol.KeepAliveResponse)
        };
    private bool _isDisposed;
    private bool _isSending;

    // ctor
    public SocketSender(IActorRef sessionActor, Socket socket, ushort sessionid) {
        this._sessionActorRef = sessionActor;
        this._socket = socket;
        this._sessionid = sessionid;

        Receive<string>(x => x == "Close", x => Dispose());
        Receive<IMessage>(SendToSocket);
    }

    public void Dispose() {
        if (_isDisposed) {
            return;
        }

        _isDisposed = true;
        _sessionActorRef.Ask("Close");

        _socket?.Close();
        _socket?.Dispose();
    }

    protected override void PostStop() {
        Dispose();
        base.PostStop();
    }

    private void SendToSocket(IMessage message) {
        // Every [Server Message] line and box goes out as the Manager's Announcements tab wants it, or not at all.
        if (message is EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE serverMessage) {
            message = Imlight.CoreLib.Game.Tools.ServerMessages.Apply(serverMessage);
            if (message is null) {
                return;
            }
        }

        if (_isDisposed || !_socket.Connected) {
            LogDroppedPacket(message, _isDisposed ? "disposed" : "not connected");
            Dispose();

            return;
        }
        if (_isSending) {
            Logger.Error("SessionActor {SessionId} send failure: " +
                         "Synchronous send operation already in progress.", Logger.Args(_sessionid));
                         
            return;
        }

        _isSending = true;

        try {
            var data = FixLongFrameLength(MessageEncoder.Encode(message));
            var bytesSent = _socket.Send(data);
            if (bytesSent != data.Length) {
                throw new SessionFatalException(
                    $"SessionActor [{_sessionid}] send failure: " +
                    $"Sent {bytesSent} bytes out of {data.Length} bytes.");
            }
        }
        catch (SocketException ex) {
            throw new SessionFatalException($"SessionActor [{_sessionid}] send failure: {ex.SocketErrorCode}");
        }
        catch (InvalidOperationException ex) {
            // Includes ObjectDisposedException, thrown when the listener side closed the shared socket.
            LogDroppedPacket(message, ex.GetType().Name);
            Dispose();

            return;
        }
        finally {
            _isSending = false;
        }

        LogSentPacket(message);
    }

    // [Advanced] LongFrameFix. Messages over about 30 KB use the long frame form: 0xF00D, 0x8000, then a 32-bit length.
    // Imcodec writes only the message body there, but the short form counts every byte after the length field (flags,
    // message header, body and the trailing null), so the game read the frame 9 bytes short and dropped the connection
    // on any big bazaar list. This writes the long length the way the short form counts.
    private static bool s_longFrameFix => ConfigurationManager.GetValue("Advanced.LongFrameFix", true);
    private const int LONG_FRAME_HEADER = 8;

    private static byte[] FixLongFrameLength(byte[] data) {
        if (s_longFrameFix && data.Length > LONG_FRAME_HEADER
            && BitConverter.ToUInt16(data, 2) == 0x8000) {
            BitConverter.TryWriteBytes(data.AsSpan(4, 4), (uint) (data.Length - LONG_FRAME_HEADER));
        }

        return data;
    }

    private void LogSentPacket(IMessage packet) {
        if (packet is ControlMessageProtocol.SessionOffer) {
            Logger.Debug("SessionActor {SessionId} SessionOffer handed to the socket {Milliseconds:F1} ms after the session started.",
                Logger.Args(_sessionid, Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds));
        }

        if (!_suppressedPackets.Contains(packet.GetType())) {
            Logger.Verbose("SessionActor {SessionId} sent KiNP packet {ScopedMessageName}",
                Logger.Args(_sessionid, GetScopedMessageName(packet)));
        }
    }

    private void LogDroppedPacket(IMessage packet, string detail) =>
        Logger.Debug("SessionActor {SessionId} dropped {ScopedMessageName}: socket closed / disposed ({Detail})",
            Logger.Args(_sessionid, GetScopedMessageName(packet), detail));

    private static string GetScopedMessageName(IMessage packet) => packet
        .GetType()
        .ToString()
        .Split('.')[^1]
        .Replace('+', '.');

}
