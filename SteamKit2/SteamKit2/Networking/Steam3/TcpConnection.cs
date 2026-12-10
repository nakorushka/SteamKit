/*
 * This file is subject to the terms and conditions defined in
 * file 'license.txt', which is part of this source code package.
 */

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Org.Mentalis.Network.ProxySocket.Models;

namespace SteamKit2;

class TcpConnection : IConnection
{
    const uint MAGIC = 0x31305456; // "VT01"

    private ILogContext log;
    private Socket? socket;
    private Thread? netThread;
    private NetworkStream? netStream;
    private BinaryReader? netReader;
    private BinaryWriter? netWriter;

    private CancellationTokenSource? cancellationToken;
    private object netLock;

    public TcpConnection(ILogContext log)
    {
        this.log = log ?? throw new ArgumentNullException( nameof( log ) );
        netLock = new object();
    }

    public event EventHandler<NetMsgEventArgs>? NetMsgReceived;

    public event EventHandler? Connected;

    public event EventHandler<DisconnectedEventArgs>? Disconnected;

    public EndPoint? CurrentEndPoint { get; private set; }

    public ProtocolTypes ProtocolTypes => ProtocolTypes.Tcp;

    private void Shutdown()
    {
        try
        {
            if (socket != null && socket.Connected)
            {
                socket.Shutdown(SocketShutdown.Both);
                socket.Disconnect( true );
            }
        }
        catch
        {
            // Shutdown is throwing when the remote end closes the connection before SteamKit attempts to
            // so this should be safe as a no-op
            // see: https://bitbucket.org/VoiDeD/steamre/issue/41/socketexception-thrown-when-closing
        }
    }

    private void Release( bool userRequestedDisconnect )
    {
        lock (netLock)
        {
            if (cancellationToken != null)
            {
                cancellationToken.Dispose();
                cancellationToken = null;
            }

            if (netWriter != null)
            {
                netWriter.Dispose();
                netWriter = null;
            }

            if (netReader != null)
            {
                netReader.Dispose();
                netReader = null;
            }

            if (netStream != null)
            {
                netStream.Dispose();
                netStream = null;
            }

            if (socket != null)
            {
                socket.Dispose();
                socket = null;
            }
        }

        Disconnected?.Invoke( this, new DisconnectedEventArgs( userRequestedDisconnect ) );
    }

    private void ConnectCompleted(bool success, bool viaProxy)
    {
        // Always discard result if our request was cancelled
        // If we have no cancellation token source, we were already Release()'ed
        if (cancellationToken?.IsCancellationRequested ?? true)
        {
            log.LogDebug( nameof( TcpConnection ), "Connection request to {0} was cancelled", CurrentEndPoint );
            if (success) Shutdown();
            Release( userRequestedDisconnect: true );
            return;
        }
        else if (!success)
        {
            log.LogDebug( nameof( TcpConnection ), "Failed connecting to {0}", CurrentEndPoint );
            Release( userRequestedDisconnect: false );
            return;
        }

        log.LogDebug( nameof( TcpConnection ), "Connected to {0}", CurrentEndPoint );
        DebugLog.Assert( socket != null, nameof( TcpConnection ), "Socket should be non-null after connecting." );

        try
        {
            lock (netLock)
            {
                netStream = new NetworkStream(socket, false);
                netReader = new BinaryReader(netStream);
                netWriter = new BinaryWriter(netStream);

                netThread = new Thread( NetLoop )
                {
                    Name = "SK2-TcpConn"
                };

                if (!viaProxy)
                    CurrentEndPoint = socket!.RemoteEndPoint;
            }

            netThread.Start();

            Connected?.Invoke( this, EventArgs.Empty );
        }
        catch (Exception ex)
        {
            log.LogDebug( nameof( TcpConnection ), "Exception while setting up connection to {0}: {1}", CurrentEndPoint, ex );
            Release( userRequestedDisconnect: false );
        }
    }

    private void TryConnect(int timeout, Proxy? proxy)
    {
        DebugLog.Assert( cancellationToken != null, nameof( TcpConnection ), "null CancellationToken in TryConnect" );

        if (cancellationToken.IsCancellationRequested)
        {
            log.LogDebug( nameof( TcpConnection ), "Connection to {0} cancelled by user", CurrentEndPoint );
            Release( userRequestedDisconnect: true );
            return;
        }

        DebugLog.Assert( socket != null, nameof( TcpConnection ), "socket should not be null when connecting (we hold the net lock)" );
        DebugLog.Assert( CurrentEndPoint != null, nameof( TcpConnection ), "CurrentEndPoint should be non-null when connecting." );

        var success = false;
        try
        {
            using var timeoutTokenSource = new CancellationTokenSource( timeout );
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken.Token, timeoutTokenSource.Token );

            if (proxy == null)
                CurrentEndPoint = ResolveEndPoint( CurrentEndPoint );

            var connectEndPoint = proxy == null ? CurrentEndPoint : ResolveProxyEndPoint( proxy );

            using var registration = connectCancellation.Token.Register( s => ( ( Socket )s! ).Dispose(), socket );
            socket.Connect( connectEndPoint );
            success = socket.Connected && (proxy == null || TryEstablishHttpTunnel( proxy, CurrentEndPoint ));
        }
        catch ( SocketException ) when ( cancellationToken.IsCancellationRequested )
        {
            // Ignore, this will be handled by ConnectCompleted.
        }
        catch ( Exception ex )
        {
            log.LogDebug( nameof( TcpConnection ), "Exception while connecting to {0}: {1}", CurrentEndPoint, ex );

        }

        ConnectCompleted( success, viaProxy: proxy != null );
    }

    private static EndPoint ResolveEndPoint(EndPoint endPoint)
    {
        if (endPoint is DnsEndPoint dnsEndPoint)
        {
            var addresses = Dns.GetHostAddresses( dnsEndPoint.Host );
            if (addresses.Length > 0)
                return new IPEndPoint( addresses[ 0 ], dnsEndPoint.Port );
        }

        return endPoint;
    }

    private static EndPoint ResolveProxyEndPoint(Proxy proxy)
    {
        if (IPAddress.TryParse( proxy.Host, out var address ))
            return new IPEndPoint( address, proxy.Port );

        return ResolveEndPoint( new DnsEndPoint( proxy.Host, proxy.Port ) );
    }

    private bool TryEstablishHttpTunnel(Proxy proxy, EndPoint targetEndPoint)
    {
        var authority = targetEndPoint switch
        {
            DnsEndPoint dnsEndPoint => $"{dnsEndPoint.Host}:{dnsEndPoint.Port}",
            IPEndPoint ipEndPoint => ipEndPoint.ToString(),
            _ => throw new InvalidOperationException( "Unsupported proxy tunnel destination." ),
        };

        var request = new StringBuilder( $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: Keep-Alive\r\n" );
        if (!string.IsNullOrWhiteSpace( proxy.UserName ) || !string.IsNullOrWhiteSpace( proxy.Password ))
        {
            var credentials = Convert.ToBase64String( Encoding.ASCII.GetBytes( $"{proxy.UserName}:{proxy.Password}" ) );
            request.Append( "Proxy-Authorization: Basic " ).Append( credentials ).Append( "\r\n" );
        }

        using var stream = new NetworkStream( socket!, ownsSocket: false );
        stream.Write( Encoding.ASCII.GetBytes( request.Append( "\r\n" ).ToString() ) );
        var statusLine = ReadProxyStatusLine( stream );
        var statusParts = statusLine?.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
        if (statusParts is not { Length: >= 2 }
            || statusParts[ 0 ] is not ("HTTP/1.0" or "HTTP/1.1")
            || !int.TryParse( statusParts[ 1 ], out var statusCode ))
        {
            log.LogDebug( nameof( TcpConnection ), "Invalid proxy CONNECT response for {0}", targetEndPoint );
            return false;
        }

        if (statusCode is >= 200 and < 300)
            return true;

        log.LogDebug( nameof( TcpConnection ), "Proxy CONNECT failed ({0}) for {1}", statusCode, targetEndPoint );
        return false;
    }

    private static string? ReadProxyStatusLine(NetworkStream stream)
    {
        // Consume only the proxy headers so a Steam packet sent immediately after them stays on the socket.
        ReadOnlySpan<byte> terminator = "\r\n\r\n"u8;
        Span<byte> value = stackalloc byte[ 1 ];
        var statusLine = new StringBuilder();
        var matched = 0;
        var readingStatusLine = true;
        for (var index = 0; index < 16384 && stream.Read( value ) == 1; index++)
        {
            if (value[ 0 ] == terminator[ matched ])
            {
                if (++matched == terminator.Length)
                    return statusLine.ToString();
            }
            else
            {
                matched = value[ 0 ] == terminator[ 0 ] ? 1 : 0;
            }

            if (readingStatusLine && value[ 0 ] == '\r')
                readingStatusLine = false;
            if (readingStatusLine)
                statusLine.Append( (char)value[ 0 ] );
        }

        return null;
    }

    /// <summary>
    /// Connects to the specified end point.
    /// </summary>
    /// <param name="endPoint">The end point to connect to.</param>
    /// <param name="timeout">Timeout in milliseconds</param>
    public void Connect(EndPoint endPoint, Proxy? proxy, int timeout)
    {
        lock ( netLock )
        {
            cancellationToken = new CancellationTokenSource();
            socket = new Socket( AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp );
            socket.ReceiveTimeout = timeout;
            socket.SendTimeout = timeout;
            CurrentEndPoint = endPoint;
            if (proxy == null)
                log.LogDebug( nameof( TcpConnection ), "Connecting to {0}...", CurrentEndPoint );
            else
                log.LogDebug( nameof( TcpConnection ), "Connecting to {0} via proxy {1}:{2}...", CurrentEndPoint, proxy.Host, proxy.Port );

            TryConnect( timeout, proxy );
        }

    }

    public void Disconnect( bool userInitiated )
    {
        lock ( netLock )
        {
            cancellationToken?.Cancel();

            Disconnected?.Invoke( this, new DisconnectedEventArgs( userInitiated ) );
        }
    }

    // this is now a steamkit meme
    /// <summary>
    /// Nets the loop.
    /// </summary>
    void NetLoop()
    {
        // poll for readable data every 100ms
        const int POLL_MS = 100;

        DebugLog.Assert( cancellationToken != null, nameof( TcpConnection ), "null cancellationToken in NetLoop" );

        while (!cancellationToken.IsCancellationRequested)
        {
            bool canRead = false;

            try
            {
                canRead = socket!.Poll(POLL_MS * 1000, SelectMode.SelectRead);
            }
            catch (SocketException ex)
            {
                log.LogDebug( nameof( TcpConnection ), "Socket exception while polling: {0}", ex );
                break;
            }

            if (!canRead)
            {
                // nothing to read yet
                continue;
            }

            byte[] packData;

            try
            {
                // read the packet off the network
                packData = ReadPacket();
            }
            catch (IOException ex)
            {
                log.LogDebug( nameof( TcpConnection ), "Socket exception occurred while reading packet: {0}", ex );
                break;
            }

            try
            {
                NetMsgReceived?.Invoke( this, new NetMsgEventArgs( packData, CurrentEndPoint! ) );
            }
            catch (Exception ex)
            {
                log.LogDebug( nameof( TcpConnection ), "Unexpected exception propogated back to NetLoop: {0}", ex );
            }
        }

        // Thread is shutting down, ensure socket is shut down and disposed
        bool userShutdown = cancellationToken.IsCancellationRequested;

        if ( userShutdown )
        {
            Shutdown();
        }
        Release( userShutdown );
    }

    byte[] ReadPacket()
    {
        // the tcp packet header is considerably less complex than the udp one
        // it only consists of the packet length, followed by the "VT01" magic
        uint packetLen;
        uint packetMagic;

        try
        {
            packetLen = netReader!.ReadUInt32();
            packetMagic = netReader.ReadUInt32();
        }
        catch (IOException ex)
        {
            throw new IOException("Connection lost while reading packet header.", ex);
        }

        if (packetMagic != TcpConnection.MAGIC)
        {
            throw new IOException("Got a packet with invalid magic!");
        }

        // rest of the packet is the physical data
        byte[] packData = netReader.ReadBytes((int)packetLen);

        if (packData.Length != packetLen)
        {
            throw new IOException("Connection lost while reading packet payload");
        }

        return packData;
    }

    public void Send( byte[] data )
    {
        lock ( netLock )
        {
            if (socket == null || netStream == null)
            {
                log.LogDebug( nameof( TcpConnection ), "Attempting to send client data when not connected." );
                return;
            }

            try
            {
                netWriter!.Write((uint)data.Length);
                netWriter.Write(MAGIC);
                netWriter.Write(data);
            }
            catch (IOException ex)
            {
                log.LogDebug( nameof( TcpConnection ), "Socket exception while writing data: {0}", ex );
            }
        }
    }

    public IPAddress GetLocalIP()
    {
        lock (netLock)
        {
            if (socket == null)
            {
                return IPAddress.None;
            }

            try
            {
                return NetHelpers.GetLocalIP(socket);
            }
            catch (Exception ex)
            {
                log.LogDebug( nameof( TcpConnection ), "Socket exception trying to read bound IP: {0}", ex );
                return IPAddress.None;
            }
        }
    }
}
