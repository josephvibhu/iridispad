using System.Collections.Concurrent;
using System.Net;
using PadSync.Hub.Models;
using SIPSorcery.Net;

namespace PadSync.Hub.Services;

/// <summary>
/// Pure-LAN Unordered/Unreliable WebRTC UDP DataChannel engine (powered by SIPSorcery).
/// Eliminates TCP head-of-line blocking on Wi-Fi: if a mobile gamepad packet drops in transit,
/// old coordinates are skipped immediately and fresh packets hit ViGEmBus with zero stall!
/// </summary>
public sealed class WebRtcPadService : IDisposable
{
    private readonly HubLoggerService _logger;
    private readonly NetworkDiscoveryService _network;
    private readonly ConcurrentDictionary<string, RTCPeerConnection> _peers = new();
    private readonly ConcurrentDictionary<string, RTCDataChannel> _dataChannels = new();

    public WebRtcPadService(HubLoggerService logger, NetworkDiscoveryService network)
    {
        _logger = logger;
        _network = network;
    }

    public async Task<(string? AnswerSdp, string? Error)> HandleOfferAsync(
        string sessionId,
        string offerSdp,
        Action<PadInputFrame> onInputFrame,
        Action<int> onPingUpdated,
        Action<bool> onUdpStateChanged,
        CancellationToken ct = default)
    {
        ClosePeer(sessionId);

        try
        {
            // Pure LAN host ICE candidates bound to the PC's real Wi-Fi/Ethernet IP (e.g., 10.0.0.217)
            // so SIPSorcery doesn't advertise unreachable WSL/Hyper-V virtual adapters to the phone!
            var cfg = new RTCConfiguration
            {
                iceServers = new List<RTCIceServer>(),
                X_BindAddress = IPAddress.TryParse(_network.HostIp, out var lanIp) ? lanIp : null
            };

            var pc = new RTCPeerConnection(cfg);
            _peers[sessionId] = pc;

            var gatheringDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            pc.onicegatheringstatechange += state =>
            {
                if (state == RTCIceGatheringState.complete)
                    gatheringDone.TrySetResult(true);
            };

            pc.oniceconnectionstatechange += iceState =>
            {
                if (iceState is RTCIceConnectionState.failed or RTCIceConnectionState.disconnected)
                {
                    _logger.Warn("WebRTC UDP", $"ICE {iceState} for {sessionId} (check Windows Firewall inbound UDP for IridisPad.exe; staying on WebSocket fallback).");
                    onUdpStateChanged(false);
                }
            };

            pc.onconnectionstatechange += state =>
            {
                if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                {
                    onUdpStateChanged(false);
                }
            };

            pc.ondatachannel += dc =>
            {
                dc.onopen += () =>
                {
                    _dataChannels[sessionId] = dc;
                    onUdpStateChanged(true);
                    _logger.Success("WebRTC UDP", $"Session {sessionId} upgraded to Bidirectional Unordered UDP DataChannel (input + game rumble!).");
                };

                dc.onclose += () =>
                {
                    _dataChannels.TryRemove(sessionId, out _);
                    onUdpStateChanged(false);
                };

                dc.onmessage += (channel, protocol, data) =>
                {
                    if (data is null || data.Length == 0) return;

                    byte packetType = data[0];
                    if (packetType == PadInputFrame.TypeInput && PadInputFrame.TryParse(data, out var frame))
                    {
                        onInputFrame(frame);
                    }
                    else if (packetType == PadInputFrame.TypePing && data.Length >= 9)
                    {
                        if (data.Length >= 11)
                        {
                            int reportedPing = BitConverter.ToUInt16(data, 9);
                            onPingUpdated(reportedPing);
                        }
                        try
                        {
                            byte[] pong = PadFeedbackPacket.CreatePong(data.AsSpan(1, 8));
                            channel.send(pong);
                        }
                        catch { }
                    }
                };
            };

            var setRemoteResult = pc.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = offerSdp
            });

            if (setRemoteResult != SetDescriptionResultEnum.OK)
            {
                ClosePeer(sessionId);
                return (null, $"Invalid SDP offer ({setRemoteResult}).");
            }

            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer);

            // Wait briefly for host LAN UDP ICE candidates to be embedded in localDescription.sdp
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1000);
            try { await gatheringDone.Task.WaitAsync(timeoutCts.Token); } catch { }

            string finalSdp = pc.localDescription?.sdp.ToString() ?? answer.sdp;
            _logger.Info("WebRTC UDP", $"Sent LAN UDP SDP answer ({_network.HostIp}) to {sessionId}; waiting for DataChannel open...");
            return (finalSdp, null);
        }
        catch (Exception ex)
        {
            ClosePeer(sessionId);
            _logger.Warn("WebRTC UDP", $"Offer setup failed for {sessionId} (falling back to WebSocket): {ex.Message}");
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// Sends game rumble / lightbar feedback directly over the unordered WebRTC UDP DataChannel
    /// when open, avoiding TCP head-of-line delay on Wi-Fi.
    /// </summary>
    public bool TrySendFeedback(string sessionId, byte[] payload)
    {
        if (_dataChannels.TryGetValue(sessionId, out var dc) && dc.readyState == RTCDataChannelState.open)
        {
            try
            {
                dc.send(payload);
                return true;
            }
            catch { }
        }
        return false;
    }

    public void ClosePeer(string sessionId)
    {
        _dataChannels.TryRemove(sessionId, out _);
        if (_peers.TryRemove(sessionId, out var pc))
        {
            try { pc.Close("session ended"); } catch { }
            try { pc.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        foreach (var id in _peers.Keys.ToList())
            ClosePeer(id);
    }
}
