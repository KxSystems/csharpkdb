using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace kx
{
    /// <summary>
    /// An extended class of <see cref="TcpClient"/> that serves as a connector class for 
    /// interfacing with a KDB+ process.
    /// </summary>
    /// <remarks>
    /// This class is essentially a serializer/deserializer of .NET types 
    /// to/from the KDB+ IPC wire format, enabling remote method invocation in KDB+ via TCP/IP.
    /// </remarks>
    public class c : IDisposable
    {
        private readonly Socket _socket;

        private readonly Stream _clientStream;

        private bool disposed;

        private const int DefaultMaxBufferSize = 65536;

        private const long Year2000Ticks = 630822816000000000L;

        private const int KMinInt32 = int.MinValue;

        private const long KMinInt64 = long.MinValue;

        private const double NullDouble = double.NaN;

        private static readonly DateTime KMinDateTime = DateTime.MinValue.AddTicks(1L);

        private static readonly DateTime KMaxDateTime = DateTime.MaxValue;

        private static readonly object[] KNullValues = new object[20]
        {
            null,
            false,
            default(Guid),
            null,
            (byte)0,
            short.MinValue,
            KMinInt32,
            KMinInt64,
            (float)NullDouble,
            NullDouble,
            ' ',
            "",
            new DateTime(0L,DateTimeKind.Unspecified),
            new Month(KMinInt32),
            new Date(KMinInt32),
            new DateTime(0L,DateTimeKind.Unspecified),
            new KTimespan(KMinInt64),
            new Minute(KMinInt32),
            new Second(KMinInt32),
            new TimeSpan(KMinInt64)
        };

        private static readonly char[] KNullCharIds = " bg xhijefcspmdznuvt"
            .ToCharArray();

        private static readonly int[] NumberOfBytesForType = new int[20]
        {
            0,
            1,
            16,
            0,
            1,
            2,
            4,
            8,
            4,
            8,
            1,
            0,
            8,
            4,
            4,
            8,
            8,
            4,
            4,
            4
        };

        private readonly int _maxBufferSize;

        private readonly int _versionNumber;

        private readonly bool _isLoopback;

        /// <summary>
        /// The buffer used to store the incoming message bytes from the remote prior to de-serialization.
        /// </summary>
        private byte[] _readBuffer;

        /// <summary>
        /// The buffer used to store the outgoing message bytes when serializing an object.
        /// </summary>
        private byte[] _writeBuffer;

        /// <summary>
        /// The current position of the de-serializer within the read buffer.
        /// </summary>
        private int _readPosition;

        /// <summary>
        /// The current position of the serialiser within the write buffer.
        /// </summary>
        private int _writePosition;

        /// <summary>
        /// A boolean flag indicating the Endianness of a message.
        /// </summary>
        private bool _isLittleEndian;

        /// <summary>
        /// Specifies the IP address family preference to use when establishing a TCP connection.
        /// </summary>
        /// <remarks>
        /// Use this option to control whether a connection should be attempted using IPv4,
        /// IPv6, or a dual-mode socket that can support both IPv4 and IPv6 where the
        /// operating system and network configuration allow it.
        /// </remarks>
        public enum IpVersionPreference
        {
            /// <summary>
            /// Use IPv4 only.
            /// </summary>
            /// <remarks>
            /// Creates or selects a socket that uses <see cref="System.Net.Sockets.AddressFamily.InterNetwork"/>.
            /// </remarks>
            IPv4,

            /// <summary>
            /// Use IPv6 only.
            /// </summary>
            /// <remarks>
            /// Creates or selects a socket that uses <see cref="System.Net.Sockets.AddressFamily.InterNetworkV6"/>
            /// without accepting IPv4-mapped IPv6 addresses.
            /// </remarks>
            IPv6,

            /// <summary>
            /// Use a dual-mode socket that can support both IPv4 and IPv6.
            /// </summary>
            /// <remarks>
            /// Creates or selects an IPv6 socket with <see cref="System.Net.Sockets.Socket.DualMode"/>
            /// enabled, allowing both IPv6 addresses and IPv4-mapped IPv6 addresses where supported.
            /// </remarks>
            DualStack
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c" /> with a specified host and port 
        /// to connect to.
        /// </summary>
        /// <param name="host">The host to connect to.</param>
        /// <param name="port">The port to connect to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="host" /> was null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="port" /> must be between <see cref="System.Net.IPEndPoint.MinPort" /> and <see cref="System.Net.IPEndPoint.MaxPort" /></exception>
        /// <exception cref="KException">Unable to connect to KDB+ process, access denied or process unavailable.</exception>
        public c(string host, int port) : this(host, port, Environment.UserName) { }

        private c(
            string host,
            int port,
            string userPassword,
            int maxBufferSize,
            KdbTlsOptions tlsOptions,
            bool uds,
            IpVersionPreference ipVersionPreference)
        {
            ValidateConnectionArguments(host, port, userPassword, uds);
            _maxBufferSize = maxBufferSize;
            _socket = CreateSocket(uds, ipVersionPreference);
            try
            {
                if(uds)
                    _socket.Connect(UnixEndpoint(host));
                else
                    _socket.Connect(host, port);

                _isLoopback = IsLocalSocket(_socket, uds);
                _clientStream = new NetworkStream(_socket);
                if (tlsOptions != null && tlsOptions.Enabled)
                {
                    var ssl = CreateTlsStream(_clientStream, tlsOptions);
                    _clientStream = ssl;
                    ssl.AuthenticateAsClient(tlsOptions.TargetHost ?? host,
                        tlsOptions.ClientCertificates, tlsOptions.EnabledSslProtocols ?? SslProtocols.None,
                        CheckRevocation(tlsOptions));
                }

                byte[] login = EncodeLogin(userPassword);
                _clientStream.Write(login, 0, login.Length);
                if (_clientStream.Read(login, 0, 1) != 1)
                    throw new KException("access");
                _versionNumber = Math.Min(login[0], (byte)3);
            }
            catch
            {
                _socket.Dispose();
                _clientStream?.Dispose();
                throw;
            }
        }

        private c(Socket socket, Stream stream, int maxBufferSize, byte version, bool isLoopback)
        {
            _socket = socket;
            _clientStream = stream;
            _maxBufferSize = maxBufferSize;
            _versionNumber = Math.Min(version, (byte)3);
            _isLoopback = isLoopback;
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c" /> with a specified host and port
        /// to connect to, a username/password for authentication, an optional maximum buffersize and
        /// an optional flag indicating whether to use TLS.
        /// The maximum transmissible message size is 2GB due to a limitation with the maximum array size in C sharp,
        /// therefore <a href="https://code.kx.com/q/basics/ipc/#handshake">capability 3</a> will be used within the kdb+ handshake.
        /// </summary>
        /// <param name="host">The host to connect to.</param>
        /// <param name="port">The port to connect to.</param>
        /// <param name="userPassword">The username and passsword, as "username:password" for remote authorisation.</param>
        /// <param name="maxBufferSize">The maximum buffer size, default is 65536.</param>
        /// <param name="useTLS">A boolean flag indicating whether or not TLS authentication is enabled, default is false.</param>
        /// <param name="ipVersionPreference">The IP address family preference to use when establishing a TCP connection.</param>
        /// <exception cref="ArgumentNullException"><paramref name="host" /> or <paramref name="userPassword" /> was null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="port" /> must be between <see cref="System.Net.IPEndPoint.MinPort" /> and <see cref="System.Net.IPEndPoint.MaxPort" /></exception>
        /// <exception cref="KException">Unable to connect to KDB+ process, access denied or process unavailable.</exception>
        public c(
            string host,
            int port,
            string userPassword,
            int maxBufferSize = DefaultMaxBufferSize,
            bool useTLS = false,
            IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4)
            : this(host, port, userPassword, maxBufferSize, useTLS ? KdbTls.Default(host) : KdbTlsOptions.Disabled, false, ipVersionPreference)
        {
        }

        /// <param name="host">The hostname or IP address of the KDB+ server.</param>
        /// <param name="port">The TCP port of the KDB+ server.</param>
        /// <param name="userPassword">The username/password string used for authentication.</param>
        /// <param name="maxBufferSize">The maximum buffer size used for IPC messages.</param>
        /// <param name="tlsOptions">The TLS options to use for the connection.</param>
        /// <param name="ipVersionPreference">The IP address family preference to use when establishing a TCP connection.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="host"/> or <paramref name="userPassword"/> was null.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="port"/> must be between <see cref="IPEndPoint.MinPort"/> and
        /// <see cref="IPEndPoint.MaxPort"/>.
        /// </exception>
        /// <exception cref="KException">
        /// Unable to connect to the KDB+ process, access denied, or process unavailable.
        /// </exception>
        public c(
            string host,
            int port,
            string userPassword,
            int maxBufferSize,
            KdbTlsOptions tlsOptions,
            IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4)
            : this(host,port,userPassword,maxBufferSize,tlsOptions ?? KdbTlsOptions.Disabled,false,ipVersionPreference)
        {
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c" /> using a Unix Domain Socket connection.
        /// The maximum transmissible message size is 2GB due to a limitation with the maximum array size in C sharp,
        /// therefore <a href="https://code.kx.com/q/basics/ipc/#handshake">capability 3</a> will be used within the kdb+ handshake.
        /// </summary>
        /// <param name="file">uds file e.g. "/tmp/kx.5010" is the default with kdb+ listening on port 5010</param>
        /// <param name="userPassword">The username and passsword, as "username:password" for remote authorisation.</param>
        /// <param name="maxBufferSize">The maximum buffer size, default is 65536.</param>
        /// <param name="ipVersionPreference">The IP address family preference to use when establishing a TCP connection.</param>
        /// <exception cref="ArgumentNullException"><paramref name="file" /> or <paramref name="userPassword" /> was null.</exception>
        /// <exception cref="KException">Unable to connect to KDB+ process, access denied or process unavailable.</exception>
        /// <exception cref="PlatformNotSupportedException">The current OS does not support Unix Domain Sockets</exception>
        public c(
            string file,
            string userPassword,
            int maxBufferSize = DefaultMaxBufferSize,
            IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4)
            : this(file, 0, userPassword, maxBufferSize, KdbTlsOptions.Disabled, true, ipVersionPreference)
        {
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c"/> using a Unix Domain Socket connection,
        /// a username/password for authentication, a maximum buffer size, and explicit TLS options.
        /// </summary>
        /// <param name="file">The Unix Domain Socket file path.</param>
        /// <param name="userPassword">The username/password string used for authentication.</param>
        /// <param name="maxBufferSize">The maximum buffer size used for IPC messages.</param>
        /// <param name="tlsOptions">The TLS options to use for the connection.</param>
        /// <param name="ipVersionPreference">The IP address family preference to use when establishing a TCP connection.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="file"/> or <paramref name="userPassword"/> was null.
        /// </exception>
        /// <exception cref="KException">
        /// Unable to connect to the KDB+ process, access denied, or process unavailable.
        /// </exception>
        /// <exception cref="PlatformNotSupportedException">
        /// The current operating system does not support Unix Domain Sockets.
        /// </exception>
        public c(
            string file,
            string userPassword,
            int maxBufferSize,
            KdbTlsOptions tlsOptions,
            IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4)
            : this(file, 0, userPassword, maxBufferSize, tlsOptions ?? KdbTlsOptions.Disabled, true, ipVersionPreference)
        {
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c"/>
        /// </summary>
        /// <remarks>
        /// Parameterless constructor intended for unit-testing only and access to global members.
        /// </remarks>
        protected c()
        {
            _maxBufferSize = DefaultMaxBufferSize;
            _versionNumber = 3;
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c"/> with a specified
        /// KDB+ version number.
        /// </summary>
        /// <param name="versionNumber">The KDB+ version number to use for testing.</param>
        /// <remarks>
        /// Test constructor intended for unit-testing only, keep internal.
        /// </remarks>
        internal c(int versionNumber)
        {
            _maxBufferSize = DefaultMaxBufferSize;
            _versionNumber = versionNumber;
        }

        /// <summary>
        /// Initialises a new instance of <see cref="c"/> with a specified
        /// client-stream.
        /// </summary>
        /// <param name="clientStream">The client-stream.</param>
        /// <remarks>
        /// Test constructor intended for unit-testing only, keep internal.
        /// </remarks>
        internal c(Stream clientStream)
            : this(clientStream, 3)
        {

        }

        /// <summary>
        /// Initialises a new instance of <see cref="c"/> with a specified
        /// client-stream and version-number.
        /// </summary>
        /// <param name="clientStream">The client-stream.</param>
        /// <param name="versionNumber">The KDB+ version number to use for testing.</param>
        /// <remarks>
        /// Test constructor intended for unit-testing only, keep internal.
        /// </remarks>
        internal c(Stream clientStream, int versionNumber)
        {
            _clientStream = clientStream;
            _maxBufferSize = DefaultMaxBufferSize;
            _versionNumber = versionNumber;
        }


        /// <summary>Connects over TCP using the current user's name and a connection deadline.</summary>
        public static Task<c> ConnectAsync(string host, int port, TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            ConnectAsync(host, port, Environment.UserName, timeout, cancellationToken: cancellationToken);

#pragma warning disable S107 // Keep the public overload and its optional arguments source-compatible.
        /// <summary>Connects over TCP and completes TLS (if enabled) and the kdb+ login within one timeout.</summary>
        public static Task<c> ConnectAsync(string host, int port, string userPassword, TimeSpan timeout,
            int maxBufferSize = DefaultMaxBufferSize,
            KdbTlsOptions tlsOptions = null, IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4,
            CancellationToken cancellationToken = default) =>
            OpenAsync(new ConnectionTarget(host, port, false), userPassword, timeout, maxBufferSize,
                tlsOptions, ipVersionPreference, cancellationToken);
#pragma warning restore S107

        /// <summary>Connects over a Unix-domain socket and completes the kdb+ login within one timeout.</summary>
        public static Task<c> ConnectAsync(string file, string userPassword, TimeSpan timeout,
            int maxBufferSize = DefaultMaxBufferSize,
            KdbTlsOptions tlsOptions = null, CancellationToken cancellationToken = default) =>
            OpenAsync(new ConnectionTarget(file, 0, true), userPassword, timeout, maxBufferSize,
                tlsOptions, IpVersionPreference.IPv4, cancellationToken);

#pragma warning disable CA2000 // Each factory returns the client to its caller, which owns disposal.
        /// <summary>Synchronously connects over TCP using the current user's name and a connection deadline.</summary>
        public static c Connect(string host, int port, TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            ConnectAsync(host, port, timeout, cancellationToken).GetAwaiter().GetResult();

#pragma warning disable S107 // Keep the public overload and its optional arguments source-compatible.
        /// <summary>Synchronously connects over TCP with a deadline for the entire connection attempt.</summary>
        public static c Connect(string host, int port, string userPassword, TimeSpan timeout,
            int maxBufferSize = DefaultMaxBufferSize,
            KdbTlsOptions tlsOptions = null, IpVersionPreference ipVersionPreference = IpVersionPreference.IPv4,
            CancellationToken cancellationToken = default) =>
            ConnectAsync(host, port, userPassword, timeout, maxBufferSize,
                tlsOptions, ipVersionPreference, cancellationToken).GetAwaiter().GetResult();
#pragma warning restore S107

        /// <summary>Synchronously connects over a Unix-domain socket with a connection deadline.</summary>
        public static c Connect(string file, string userPassword, TimeSpan timeout,
            int maxBufferSize = DefaultMaxBufferSize,
            KdbTlsOptions tlsOptions = null, CancellationToken cancellationToken = default) =>
            ConnectAsync(file, userPassword, timeout, maxBufferSize,
                tlsOptions, cancellationToken).GetAwaiter().GetResult();
#pragma warning restore CA2000

        private readonly struct ConnectionTarget
        {
            public ConnectionTarget(string host, int port, bool usesUnixSocket)
            {
                Host = host;
                Port = port;
                UsesUnixSocket = usesUnixSocket;
            }

            public string Host { get; }
            public int Port { get; }
            public bool UsesUnixSocket { get; }
        }

        private static async Task<c> OpenAsync(ConnectionTarget target, string userPassword, TimeSpan timeout,
            int maxBufferSize, KdbTlsOptions tlsOptions, IpVersionPreference preference,
            CancellationToken cancellationToken)
        {
            ValidateConnectionArguments(target.Host, target.Port, userPassword, target.UsesUnixSocket);
            if (timeout != Timeout.InfiniteTimeSpan &&
                (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(timeout));

            cancellationToken.ThrowIfCancellationRequested();
            if (timeout == TimeSpan.Zero)
                throw new TimeoutException("The kdb+ connection attempt timed out.");

            // One winner owns the outcome, including the race between login success and expiry.
            var result = new TaskCompletionSource<(Stream Stream, byte Version, bool IsLoopback)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (var deadline = new CancellationTokenSource())
            using (cancellationToken.Register(() => result.TrySetCanceled(cancellationToken)))
            using (deadline.Token.Register(() => result.TrySetException(
                new TimeoutException("The kdb+ connection attempt timed out."))))
            {
                if (timeout != Timeout.InfiniteTimeSpan)
                    deadline.CancelAfter((int)Math.Ceiling(timeout.TotalMilliseconds));

#pragma warning disable CA2000 // The returned client owns the socket after successful login.
                var socket = CreateSocket(target.UsesUnixSocket, preference);
#pragma warning restore CA2000
                try
                {
                    // Some framework implementations and user-supplied TLS callbacks can
                    // execute synchronously before returning a Task. Keep them off the caller.
                    // The worker checks whether the attempt has ended and releases its stream.
                    _ = Task.Run(() => CompleteLoginAsync(socket, target, userPassword, tlsOptions, result),
                        CancellationToken.None);
                    var login = await result.Task.ConfigureAwait(false);
                    return new c(socket, login.Stream, maxBufferSize, login.Version, login.IsLoopback);
                }
                catch
                {
                    // Abort pending I/O even on frameworks without cancellable connect or TLS.
                    socket.Dispose();
                    throw;
                }
            }
        }

        private static async Task CompleteLoginAsync(Socket socket, ConnectionTarget target, string userPassword,
            KdbTlsOptions tlsOptions, TaskCompletionSource<(Stream Stream, byte Version, bool IsLoopback)> result)
        {
            try
            {
                Stream stream = null;
                try
                {
                    if (result.Task.IsCompleted)
                        return;
                    if (target.UsesUnixSocket)
                        await socket.ConnectAsync(UnixEndpoint(target.Host)).ConfigureAwait(false);
                    else
                        await socket.ConnectAsync(target.Host, target.Port).ConfigureAwait(false);

                    stream = new NetworkStream(socket);
                    if (tlsOptions != null && tlsOptions.Enabled)
                    {
                        var ssl = CreateTlsStream(stream, tlsOptions);
                        stream = ssl;
                        await ssl.AuthenticateAsClientAsync(tlsOptions.TargetHost ?? target.Host,
                            tlsOptions.ClientCertificates, tlsOptions.EnabledSslProtocols ?? SslProtocols.None,
                            CheckRevocation(tlsOptions)).ConfigureAwait(false);
                    }

                    byte[] login = EncodeLogin(userPassword);
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP3_0_OR_GREATER
                    await stream.WriteAsync(login.AsMemory()).ConfigureAwait(false);
                    int bytesRead = await stream.ReadAsync(login.AsMemory(0, 1)).ConfigureAwait(false);
#else
                    await stream.WriteAsync(login, 0, login.Length).ConfigureAwait(false);
                    int bytesRead = await stream.ReadAsync(login, 0, 1).ConfigureAwait(false);
#endif
                    if (bytesRead != 1)
                        throw new KException("access");
                    if (result.TrySetResult((stream, login[0], IsLocalSocket(socket, target.UsesUnixSocket))))
                        stream = null; // Ownership passed to the caller.
                }
                finally
                {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP3_0_OR_GREATER
                    if (stream != null)
                        await stream.DisposeAsync().ConfigureAwait(false);
#else
                    stream?.Dispose();
#endif
                }
            }
#pragma warning disable CA1031 // Forward any setup error, including exceptions from caller callbacks.
            catch (Exception error)
#pragma warning restore CA1031
            {
                // A late failure is observed here even if the caller has already timed out.
                result.TrySetException(error);
            }
        }

        private static void ValidateConnectionArguments(string host, int port, string userPassword, bool uds)
        {
            if (host == null)
            {
                throw new ArgumentNullException(nameof(host),
                    $"Unable to initialise c. {nameof(host)} parameter cannot be null");
            }
            if (!uds && (port < 0 || port > 65535))
            {
                throw new ArgumentOutOfRangeException(nameof(port),
                    $"Unable to initialise c. {nameof(port)} parameter must be between MinPort and MaxPort");
            }
            if (userPassword == null)
            {
                throw new ArgumentNullException(nameof(userPassword),
                    $"Unable to initialise c. {nameof(userPassword)} parameter cannot be null");
            }
        }

        private static Socket CreateSocket(bool uds, IpVersionPreference preference)
        {
            if (uds)
            {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
                return new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.IP);
#else
                throw new PlatformNotSupportedException("Unix Domain Sockets are not supported by this target framework.");
#endif
            }
            switch (preference)
            {
                case IpVersionPreference.IPv4:
                    return new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                case IpVersionPreference.IPv6:
                    return new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                case IpVersionPreference.DualStack:
                    return new Socket(SocketType.Stream, ProtocolType.Tcp);
                default:
                    throw new ArgumentOutOfRangeException(nameof(preference));
            }
        }

        private static EndPoint UnixEndpoint(string path)
        {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
            return new UnixDomainSocketEndPoint(path);
#else
            _ = path; // This target cannot use the socket path.
            throw new PlatformNotSupportedException("Unix Domain Sockets are not supported by this target framework.");
#endif
        }

        private static bool IsLocalSocket(Socket socket, bool uds) =>
            uds || IPAddress.IsLoopback(((IPEndPoint)socket.RemoteEndPoint).Address);

        private static SslStream CreateTlsStream(Stream stream, KdbTlsOptions options) =>
            new SslStream(stream, false, options.RemoteCertificateValidationCallback,
                options.LocalCertificateSelectionCallback);

        private static bool CheckRevocation(KdbTlsOptions options) =>
            options.CertificateRevocationCheckMode.HasValue && options.CertificateRevocationCheckMode.GetValueOrDefault() != X509RevocationMode.NoCheck;

        private static byte[] EncodeLogin(string userPassword)
        {
            // The existing wire format terminates at the first NUL.
            string login = userPassword + "\u0003";
            int length = login.IndexOf('\0');
            if (length >= 0)
                login = login.Substring(0, length);
            Encoding encoding = e;
            var bytes = new byte[encoding.GetByteCount(login) + 1];
            encoding.GetBytes(login, 0, login.Length, bytes, 0);
            return bytes;
        }

        /// <summary>
        /// Gets or sets whether or not the resulting byte array is compressed.
        /// </summary>
        public bool IsCompressed
        {
            get;
            private set;
        }

        /// <summary>
        /// Gets or sets whether or not the resulting byte array is sync.
        /// </summary>
        public bool IsSync
        {
            get;
            private set;
        }

        /// <summary>
        /// Gets or sets whether or not the resulting byte array is a response.
        /// </summary>
        public bool IsResponse
        {
            get;
            private set;
        }

        /// <summary>
        /// Gets or sets whether zip compression is enabled.
        /// </summary>
        public bool IsZipEnabled
        {
            get;
            set;
        }

#pragma warning disable CA1819
        /// <summary>
        /// Gets the buffer used to store the incoming message bytes from the remote prior 
        /// to de-serialisation.
        /// </summary>
        protected byte[] ReadBuffer
        {
            get { return _readBuffer; }
        }
#pragma warning restore CA1819

        /// <summary>
        /// Gets or sets the current postion of the de-serialiser with the read buffer.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Read-Position cannot be less than zero.</exception>
        protected int ReadPosition
        {
            get { return _readPosition; }
            set
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value),
                        $"Unable to set Read-Position. Value must be greater than 0 but was {value}");
                }
                _readPosition = value;
            }
        }

        /// <summary>
        /// Gets a boolean flag indicating the Endianness of a message;
        /// <c>true</c> indicates little-Endian, <c>false</c> indicatse big-Endian.
        /// </summary>
        protected bool IsLittleEndian
        {
            get { return _isLittleEndian; }
        }

        /// <summary>
        /// Gets or sets character encoding for serialising/deserialising strings, 
        /// default is <see cref="Encoding.ASCII"/>.
        /// </summary>
        public static Encoding e { get; set; } = Encoding.ASCII;

        /// <summary>
        /// Gets or sets the amount of time, in milliseconds, that a synchronous send operation
        /// blocks waiting for completion. A value of zero means no timeout.
        /// </summary>
        public int SendTimeout
        {
            get { return _socket.SendTimeout; }
            set { _socket.SendTimeout = value; }
        }

        /// <summary>
        /// Gets or sets the amount of time, in milliseconds, that a synchronous receive operation
        /// blocks waiting for data. A value of zero means no timeout.
        /// </summary>
        public int ReceiveTimeout
        {
            get { return _socket.ReceiveTimeout; }
            set { _socket.ReceiveTimeout = value; }
        }

        /// <summary>
        /// Requests that the underlying stream and connection be closed.
        /// </summary>
        public void Close()
        {
            if (_clientStream != null)
            {
                _clientStream.Close();
            }
            if (_socket != null)
            {
                _socket.Close();
            }
        }

        /// <summary>
        /// Destructor
        /// </summary>
        ~c()
        {
            Dispose(false);
        }

        /// <summary>
        /// Releases unmanaged resources and performs other cleanup operations.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases unmanaged and optionally managed resources.
        /// </summary>
        /// <param name="disposing">
        /// true to release both managed and unmanaged resources; false to release only unmanaged resources.
        /// </param>
        protected virtual void Dispose(bool disposing){
            if (disposed)
            {
                return;
            }
            if(disposing)
            {
                if (_clientStream != null){
                    _clientStream.Close();
                    _clientStream.Dispose();
                }
                if (_socket != null){
                    _socket.Close();
                    _socket.Dispose();
                }
            }
            disposed = true;
        }

        /// <summary>
        /// Reads an incoming message from the remote KDB+ process async.
        /// </summary>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        public Task<object> kAsync()
        {
            return kAsync(CancellationToken.None);
        }

        /// <summary>
        /// Reads an incoming message from the remote KDB+ process async.
        /// </summary>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        public async Task<object> kAsync(CancellationToken cancellationToken)
        {
            await k0Async(cancellationToken).ConfigureAwait(false);
            return r();
        }

        /// <summary>
        /// Reads an incoming message from the remote KDB+ process.
        /// </summary>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        public object k()
        {
            k0();
            return r();
        }

        /// <summary>
        /// Sends a sync message request to the remote KDB+ process.
        /// </summary>
        /// <param name="x">The object parameter to send.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        public object k(object x)
        {
            w(1, x);
            return k();
        }

        /// <summary>
        /// Sends a sync message request to the remote KDB+ process with a 
        /// specified expression.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public object k(string s)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            return k(s.ToCharArray());
        }

        /// <summary>
        /// Sends a sync message request to the remote KDB+ process with a 
        /// specified expression and request object.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The object parameter to send.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public object k(string s, object x)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x
            };

            return k(array);
        }

        /// <summary>
        /// Sends a sync message request to the remote KDB+ process with a 
        /// specified expression and request objects.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The first object parameter to send.</param>
        /// <param name="y">The second object parameter to send.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public object k(string s, object x, object y)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x,
                y
            };

            return k(array);
        }

        /// <summary>
        /// Sends a sync message request to the remote KDB+ process with a 
        /// specified expression and request objects.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The first object parameter to send.</param>
        /// <param name="y">The second object parameter to send.</param>
        /// <param name="z">The third object parameter to send.</param>
        /// <returns>
        /// Deserialised response to request.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public object k(string s, object x, object y, object z)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x,
                y,
                z
            };

            return k(array);
        }

        /// <summary>
        /// Waits for an async message and read header.
        /// </summary>
        public void k0()
        {
            _readBuffer = new byte[8];
            read(_readBuffer);

            ParseHeader();
            _readPosition = 4;
            _readBuffer = new byte[ri() - 8];
            read(_readBuffer);

            if (IsCompressed)
            {
                UnCompress();
            }
            else
            {
                _readPosition = 0;
            }
            ParseException();
        }

        /// <summary>
        /// Waits for an async message and read header.
        /// </summary>
        public Task k0Async()
        {
            return k0Async(CancellationToken.None);
        }

        /// <summary>
        /// Waits for an async message and reads its header.
        /// </summary>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        public async Task k0Async(CancellationToken cancellationToken)
        {
            _readBuffer = new byte[8];
            await ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);

            ParseHeader();
            _readPosition = 4;
            _readBuffer = new byte[ri() - 8];

            await ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);

            if (IsCompressed)
            {
                UnCompress();
            }
            else
            {
                _readPosition = 0;
            }
            ParseException();
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        public Task ksAsync(object x)
        {
            return ksAsync(x, CancellationToken.None);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        public async Task ksAsync(object x, CancellationToken cancellationToken)
        {
            await wAsync(0, x, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public Task ksAsync(string s)
        {
            return ksAsync(s, CancellationToken.None);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public async Task ksAsync(string s, CancellationToken cancellationToken)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            await wAsync(0, s.ToCharArray(), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression 
        /// and object parameter.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The object parameter to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public Task ksAsync(string s, object x)
        {
            return ksAsync(s, x, CancellationToken.None);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression
        /// and object parameter.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The object parameter to send.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public async Task ksAsync(string s, object x, CancellationToken cancellationToken)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x
            };

            await wAsync(0, array, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression 
        /// and object parameters.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The first object parameter to send.</param>
        /// <param name="y">The second object parameter to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public Task ksAsync(string s, object x, object y)
        {
            return ksAsync(s, x, y, CancellationToken.None);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression
        /// and object parameters.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The first object parameter to send.</param>
        /// <param name="y">The second object parameter to send.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public async Task ksAsync(string s, object x, object y, CancellationToken cancellationToken)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x,
                y
            };

            await wAsync(0, array, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        public void ks(object x)
        {
            w(0, x);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public void ks(string s)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            w(0, s.ToCharArray());
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression 
        /// and object parameter.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The object parameter to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public void ks(string s, object x)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x
            };

            w(0, array);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified expression 
        /// and object parameters.
        /// </summary>
        /// <param name="s">The expression to send.</param>
        /// <param name="x">The first object parameter to send.</param>
        /// <param name="y">The second object parameter to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> parameter was null.</exception>
        public void ks(string s, object x, object y)
        {
            if (s == null)
            {
                throw new ArgumentNullException(nameof(s));
            }
            object[] array = new object[]
            {
                s.ToCharArray(),
                x,
                y
            };

            w(0, array);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        public void kn(object x)
        {
            w(1, x);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        public Task knAsync(object x)
        {
            return knAsync(x, CancellationToken.None);
        }

        /// <summary>
        /// Sends an async message to the remote KDB+ process with a specified object parameter.
        /// </summary>
        /// <param name="x">The object parameter.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        public async Task knAsync(object x, CancellationToken cancellationToken)
        {
            await wAsync(1, x, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends a response message to the remote KDB+ process.
        /// </summary>
        /// <param name="x">The response message to send.</param>
        /// <remarks>
        /// This should be called only during processing of an incoming sync message.
        /// </remarks>
        public void kr(object x)
        {
            w(2, x);
        }
        
        /// <summary>
        /// Sends a response message to the remote KDB+ process.
        /// </summary>
        /// <param name="x">The response message to send.</param>
        /// <remarks>
        /// This should be called only during processing of an incoming sync message.
        /// </remarks>
        public Task krAsync(object x)
        {
            return krAsync(x, CancellationToken.None);
        }

        /// <summary>
        /// Sends a response message to the remote KDB+ process.
        /// </summary>
        /// <param name="x">The response message to send.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        /// <remarks>
        /// This should be called only during processing of an incoming sync message.
        /// </remarks>
        public async Task krAsync(object x, CancellationToken cancellationToken)
        {
            await wAsync(2, x, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Serialises a specified object as a byte-array
        /// </summary>
        /// <param name="messageType">The type of object to be serialised.</param>
        /// <param name="x">The object to be serialised.</param>
        /// <returns>
        /// A byte-array containing the serialised object data.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="x"/> parameter was null.</exception>
        public byte[] Serialize(int messageType, object x)
        {
            return Serialize(messageType, x, IsZipEnabled);
        }

        /// <summary>
        /// Serialises a specified object as a byte-array
        /// </summary>
        /// <param name="messageType">The type of object to be serialised.</param>
        /// <param name="x">The object to be serialised.</param>
        /// <param name="zip">A boolean flag indicating whether or not zip compression is enabled.</param>
        /// <returns>
        /// A byte-array containing the serialised object data.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="x"/> parameter was null.</exception>
        public byte[] Serialize(int messageType, object x, bool zip)
        {
            if (x == null)
            {
                throw new ArgumentNullException(nameof(x),
                    $"Unable to serialize data. {nameof(x)} parameter cannot be null");
            }

            try
            {
                int length = nx(x) + 8;
                _writeBuffer = new byte[length];
                _writeBuffer[0] = 1;
                _writeBuffer[1] = (byte)messageType;
                _writePosition = 4;
                w(length);
                w(x);

                if (zip &&
                    _writePosition > 2000 &&
                    !_isLoopback)
                {
                    Compress();
                }

                return _writeBuffer;
            }
            catch (Exception ex)
            {
                throw new KException("Error occurred while trying to serialize object.", ex);
            }
        }

        /// <summary>
        /// Deserialises a specified byte-array to an object.
        /// </summary>
        /// <param name="buffer">The byte-array to be deserialised.</param>
        /// <returns>
        /// The deserialised object.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> parameter was null.</exception>
        /// <exception cref="KException">Error occurred during de-serialisation.</exception>
        public object Deserialize(byte[] buffer)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer),
                    $"Unable to deserialize data. {nameof(buffer)} parameter cannot be null");
            }

            _readBuffer = buffer;
            ParseHeader();
            
            if (IsCompressed)
            {
                UnCompress(8);
            }
            else
            {
                _readPosition = 8;
            }
            if (_readBuffer[_readPosition] == 128)
            {
                ++_readPosition;
                throw new KException(rs());
            }
            return r();
        }

        /// <summary>
        /// Reads the contents of the incoming message from the client 
        /// read-buffer.
        /// </summary>
        /// <returns>
        /// The deserialised contents from the read-buffer.
        /// </returns>
        protected object ReadObject()
        {
            return r();
        }

        /// <summary>
        /// Reads an <see cref="int"/> from the client read-buffer.
        /// </summary>
        /// <returns>
        /// A deserialised int from the client read-buffer.
        /// </returns>
        protected int ReadInt32()
        {
            return ri();
        }

        /// <summary>
        /// Writes a specified byte array directly to the underlying client stream.
        /// </summary>
        /// <param name="bytes">The byte array to be writtern to the client stream.</param>
        /// <param name="number">The number of bytes to be written to the client stream.</param>
        protected void Write(byte[] bytes, int number)
        {
            try
            {
                _clientStream.Write(bytes, 0, number);
            }
            catch (IOException)
            {
                Close();
                throw;
            }
        }

        /// <summary>
        /// Writes a specified byte array directly to the underlying client stream asynchronous.
        /// </summary>
        /// <param name="bytes">The byte array to be writtern to the client stream.</param>
        /// <param name="number">The number of bytes to be written to the client stream.</param>
        protected Task WriteAsync(byte[] bytes, int number)
        {
            return WriteAsync(bytes, number, CancellationToken.None);
        }

        /// <summary>
        /// Writes a specified byte array directly to the underlying client stream asynchronously.
        /// </summary>
        /// <param name="bytes">The byte array to be written to the client stream.</param>
        /// <param name="number">The number of bytes to be written to the client stream.</param>
        /// <param name="cancellationToken">The token used to cancel the asynchronous operation.</param>
        protected async Task WriteAsync(byte[] bytes, int number, CancellationToken cancellationToken)
        {
            try
            {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
                await _clientStream.WriteAsync(bytes.AsMemory(0, number), cancellationToken).ConfigureAwait(false);
#else
                await _clientStream.WriteAsync(bytes,0,number,cancellationToken).ConfigureAwait(false);
#endif
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
        }

        /// <summary>
        /// Gets the null object for the specified <see cref="Type"/>.
        /// </summary>
        /// <param name="type">The .NET type.</param>
        /// <returns>
        /// Instance of null object of specified KDB+ type.
        /// </returns>
        public static object NULL(Type type)
        {
            for (int i = 0; i < KNullValues.Length; i++)
            {
                if (KNullValues[i] != null &&
                    KNullValues[i].GetType() == type)
                {
                    return KNullValues[i];
                }
            }
            return null;
        }

        /// <summary>
        /// Gets the null object for the specified <see cref="char"/> id.
        /// </summary>
        /// <param name="c">The character id.</param>
        /// <returns>
        /// Instance of null object of specified KDB+ type.
        /// </returns>
        /// <exception cref="ArgumentException"><paramref name="c"/> character is not recognised.</exception>
        public static object NULL(char c)
        {
            int index = Array.IndexOf(KNullCharIds, c);

            if (index == -1)
            {
                throw new ArgumentException($"Unable to find KDB+ null for character {c}, not recognised",
                    nameof(c));
            }

            return KNullValues[index];
        }

        /// <summary>
        /// Tests whether an object is a null object of that type.
        /// </summary>
        /// <param name="x">The object to be tested for null.</param>
        /// <returns>
        /// <c>true</c> if the <paramref name="x"/> is KDB+ null; otherwise returns <c>false</c>.
        /// </returns>
        /// <remarks>
        /// qn(NULL('j')) should return <c>true</c>.
        /// </remarks>
        public static bool qn(object x)
        {
#pragma warning disable CA1062
            int t = -c.t(x);
            if (t == 2 || t > 4)
            {
                return x.Equals(KNullValues[t]);
            }
            return false;
#pragma warning restore CA1062
        }

        /// <summary>
        /// Removes the key from a keyed table. 
        /// </summary>
        /// <param name="X">The original object to convert to a <see cref="Flip"/>.</param>
        /// <returns>
        /// A simple table.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="X"/> parameter was null.</exception>
        public static Flip td(object X)
        {
            if (X == null)
            {
                throw new ArgumentNullException(nameof(X));
            }
            if (t(X) == 98)
            {
                return (Flip)X;
            }
            Dict obj = (Dict)X;
            Flip a = (Flip)obj.x;
            Flip obj2 = (Flip)obj.y;
            int j = n(a.x);
            int i = n(obj2.x);
            string[] x = new string[j + i];
            Array.Copy(a.x, 0, x, 0, j);
            Array.Copy(obj2.x, 0, x, j, i);
            object[] y = new object[j + i];
            Array.Copy(a.y, 0, y, 0, j);
            Array.Copy(obj2.y, 0, y, j, i);

            return new Flip(new Dict(x, y));
        }

        /// <summary>
        /// Returns the number of elements in a specified object.
        /// </summary>
        /// <param name="x">The object to be serialised.</param>
        /// <returns>
        /// The number of elements in an object.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="x"/> parameter was null.</exception>
        public static int n(object x)
        {
            if (x == null)
            {
                throw new ArgumentNullException(nameof(x));
            }
            Dict dict = x as Dict;
            if (dict != null)
            {
                return n(dict.x);
            }
            Flip flip = x as Flip;
            if (flip != null)
            {
                return n(flip.y[0]);
            }
            if (x is char[] carray)
            {
                return e.GetByteCount(carray);
            }
            return ((Array)x).Length;
        }

        /// <summary>
        /// Gets the object at an index of an array.
        /// </summary>
        /// <param name="x">The array to index.</param>
        /// <param name="i">The offset to index at.</param>
        /// <returns>
        /// The object at the index, or null if the object value represents 
        /// a KDB+ null value for its' type.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="x"/> parameter was null.</exception>
        public static object at(object x, int i)
        {
            if (x == null)
            {
                throw new ArgumentNullException(nameof(x));
            }
            object r = ((Array)x).GetValue(i);
            return qn(r)?null:r;
        }

        private void ParseHeader()
        {
            _isLittleEndian = (_readBuffer[0] == 1);
            IsCompressed = (_readBuffer[2] == 1);
            IsSync = (_readBuffer[1] == 1);
            IsResponse = (_readBuffer[1] == 2);
        }

        private void ParseException()
        {
            if (_readBuffer[0] == 128)
            {
                _readPosition = 1;
                throw new KException(rs());
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S1121: Keep assignment of p and h for backwards compatability")]
        private void Compress()
        {
            bool num;
            int originalSize = _writePosition;
            int f = 0;
            int h0 = 0;
            int h = 0;
            byte[] y = _writeBuffer;
            _writeBuffer = new byte[y.Length / 2];
            int c = 12;
            int d = c;
            int length = _writeBuffer.Length;
            int p = 0;
            int q;
            int r;
            int s0 = 0;
            int s = 8;
            int t = _writePosition;
            int[] a = new int[256];

            Array.Copy(y, 0, _writeBuffer, 0, 4);
            _writeBuffer[2] = 1;
            _writePosition = 8;
            w(originalSize);

            for (byte j = 0; s < t; j *= 2)
            {
                if (j == 0)
                {
                    if (d > length - 17)
                    {
                        _writePosition = originalSize;
                        _writeBuffer = y;
                        return;
                    }
                    j = 1;
                    _writeBuffer[c] = (byte)f;
                    c = d++;
                    f = 0;
                }

                num = (s > t - 3) ||
                    (p = a[h = 0xFF & (y[s] ^ y[s + 1])]) == 0 ||
                    (y[s] ^ y[p]) != 0;

                if (0 < s0)
                {
                    a[h0] = s0;
                    s0 = 0;
                }
                if (num)
                {
                    h0 = h;
                    s0 = s;
                    _writeBuffer[d++] = y[s++];
                }
                else
                {
                    a[h] = s;
                    f |= j;
                    p += 2;
                    r = s += 2;
                    q = Math.Min(s + 255, t);
                    while (y[p] == y[s] && ++s < q)
                    {
                        ++p;
                    }
                    _writeBuffer[d++] = (byte)h;
                    _writeBuffer[d++] = (byte)(s - r);
                }
            }

            _writeBuffer[c] = (byte)f;
            _writePosition = 4;
            w(d);
            _writePosition = d;
            Array.Resize(ref _writeBuffer, _writePosition);
        }

        private void UnCompress(int readPosition)
        {
            int j = 0;
            int r = 0;
            int f = 0;
            int s = 8;
            int p = s;
            short k = 0;
            _readPosition = readPosition;
            byte[] dst = new byte[ri()];
            int d = _readPosition;
            int[] aa = new int[256];
            while (s < dst.Length)
            {
                if (k == 0)
                {
                    f = (0xFF & _readBuffer[d++]);
                    k = 1;
                }
                if ((f & k) != 0)
                {
                    r = aa[0xFF & _readBuffer[d++]];
                    dst[s++] = dst[r++];
                    dst[s++] = dst[r++];
                    j = (0xFF & _readBuffer[d++]);
                    for (int i = 0; i < j; i++)
                    {
                        dst[s + i] = dst[r + i];
                    }
                }
                else
                {
                    dst[s++] = _readBuffer[d++];
                }
                while (p < s - 1)
                {
                    aa[(0xFF & dst[p]) ^ (0xFF & dst[p + 1])] = p++;
                }
                if ((f & k) != 0)
                {
                    p = (s += j);
                }
                k = (short)(k * 2);
                if (k == 256)
                {
                    k = 0;
                }
            }
            _readBuffer = dst;
            _readPosition = 8;
        }

        private void UnCompress(){
            UnCompress(0);
        }

        private void w(bool x)
        {
            _writeBuffer[_writePosition++] = (byte)(x ? 1 : 0);
        }

        private void w(byte x)
        {
            _writeBuffer[_writePosition++] = x;
        }

        private void w(short h)
        {
            _writeBuffer[_writePosition++] = (byte)h;
            _writeBuffer[_writePosition++] = (byte)(h >> 8);
        }

        private void w(int i)
        {
            w((short)i);
            w((short)(i >> 16));
        }

        private void w(Guid g)
        {
            if (_versionNumber < 3)
            {
                throw new KException("Guid not valid pre kdb+3.0");
            }
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
            Span<byte> dest = _writeBuffer.AsSpan(_writePosition, 16);
            if (!g.TryWriteBytes(dest))
                throw new InvalidOperationException();
            // Now permute to match existing on-wire format
            (dest[0], dest[3]) = (dest[3], dest[0]);
            (dest[1], dest[2]) = (dest[2], dest[1]);
            (dest[4], dest[5]) = (dest[5], dest[4]);
            (dest[6], dest[7]) = (dest[7], dest[6]);
            _writePosition += 16;
#else
            byte[] b = g.ToByteArray();
            w(b[3]);
            w(b[2]);
            w(b[1]);
            w(b[0]);
            w(b[5]);
            w(b[4]);
            w(b[7]);
            w(b[6]);
            for (int i = 8; i < 16; ++i)
                w(b[i]);
#endif
        }

        private void w(long j)
        {
            w((int)j);
            w((int)(j >> 32));
        }

        private void w(float e)
        {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
            w(BitConverter.SingleToInt32Bits(e));
#else
            byte[] bytes = BitConverter.GetBytes(e);
            foreach (byte i in bytes)
                w(i);
#endif
        }

        private void w(double f)
        {
            w(BitConverter.DoubleToInt64Bits(f));
        }

        private void w(char c)
        {
            w((byte)c);
        }

        private void w(string s)
        {
            int length = s.IndexOf('\0');
            if (length < 0)
            {
                length = s.Length;
            }
            _writePosition += e.GetBytes(s,0,length,_writeBuffer,_writePosition);
            _writeBuffer[_writePosition++] = 0;
        }

        private void w(Date d)
        {
            w(d.i);
        }

        private void w(Minute u)
        {
            w(u.i);
        }

        private void w(Month m)
        {
            w(m.i);
        }

        private void w(Second v)
        {
            w(v.i);
        }

        private void w(TimeSpan t)
        {
            if (_versionNumber < 1)
            {
                throw new KException("Timespan not valid pre kdb+2.6");
            }
            w((int)(qn(t) ? KMinInt32 : (t.Ticks / 10000)));
        }

        private void w(KTimespan t)
        {
            w(qn(t) ? KMinInt64 : (t.t.Ticks * 100));
        }

        private void w(DateTime p)
        {
            if (_versionNumber < 1)
            {
                throw new KException("Timestamp not valid pre kdb+2.6");
            }
            w(qn(p) ? KMinInt64 : (100 * (p.Ticks - Year2000Ticks)));
        }

        private void w(object x)
        {
            int t = c.t(x);
            w((byte)t);
            switch (t)
            {
                case -1:
                    w((bool)x);
                    return;
                case -2:
                    w((Guid)x);
                    return;
                case -4:
                    w((byte)x);
                    return;
                case -5:
                    w((short)x);
                    return;
                case -6:
                    w((int)x);
                    return;
                case -7:
                    w((long)x);
                    return;
                case -8:
                    w((float)x);
                    return;
                case -9:
                    w((double)x);
                    return;
                case -10:
                    w((char)x);
                    return;
                case -11:
                    w((string)x);
                    return;
                case -12:
                    w((DateTime)x);
                    return;
                case -13:
                    w((Month)x);
                    return;
                case -14:
                    w((Date)x);
                    return;
                case -15:
                    w((DateTime)x);
                    return;
                case -16:
                    w((KTimespan)x);
                    return;
                case -17:
                    w((Minute)x);
                    return;
                case -18:
                    w((Second)x);
                    return;
                case -19:
                    w((TimeSpan)x);
                    return;
            }
            if (t == 99)
            {
                Dict r2 = (Dict)x;
                w(r2.x);
                w(r2.y);
                return;
            }
            _writeBuffer[_writePosition++] = 0;
            if (t == 98)
            {
                Flip r = (Flip)x;
                _writeBuffer[_writePosition++] = 99;
                w(r.x);
                w(r.y);
                return;
            }
            w(n(x));
            switch (t)
            {
                case 0:
                    {
                        foreach (object obj in (object[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 1:
                    {
                        foreach (bool obj in (bool[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 2:
                    {
                        foreach (Guid obj in (Guid[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 4:
                    {
                        foreach (byte obj in (byte[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 5:
                    {
                        Buffer.BlockCopy(((short[])x),0,_writeBuffer,_writePosition,((short[])x).Length*2);
                        _writePosition+=((short[])x).Length*2;
                        break;
                    }
                case 6:
                    {
                        Buffer.BlockCopy(((int[])x),0,_writeBuffer,_writePosition,((int[])x).Length*4);
                        _writePosition+=((int[])x).Length*4;
                        break;
                    }
                case 7:
                    {
                        Buffer.BlockCopy(((long[])x),0,_writeBuffer,_writePosition,((long[])x).Length*8);
                        _writePosition+=((long[])x).Length*8;
                        break;
                    }
                case 8:
                    {
                        Buffer.BlockCopy(((float[])x),0,_writeBuffer,_writePosition,((float[])x).Length*4);
                        _writePosition+=((float[])x).Length*4;
                        break;
                    }
                case 9:
                    {
                        Buffer.BlockCopy(((double[])x),0,_writeBuffer,_writePosition,((double[])x).Length*8);
                        _writePosition+=((double[])x).Length*8;
                        break;
                    }
                case 10:
                    {
                        char[] chars = (char[])x;
                        _writePosition += e.GetBytes(chars,0,chars.Length,_writeBuffer,_writePosition);
                        break;
                    }
                case 11:
                    {
                        foreach (string obj in (string[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 12:
                    {
                        foreach (DateTime obj in (DateTime[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 13:
                    {
                        foreach (Month obj in (Month[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 14:
                    {
                        foreach (Date obj in (Date[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 15:
                    {
                        foreach (DateTime obj in (DateTime[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 16:
                    {
                        foreach (KTimespan obj in (KTimespan[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 17:
                    {
                        foreach (Minute obj in (Minute[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 18:
                    {
                        foreach (Second obj in (Second[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
                case 19:
                    {
                        foreach (TimeSpan obj in (TimeSpan[])x)
                        {
                            w(obj);
                        }
                        break;
                    }
            }
        }

        private void w(int i, object x)
        {
            byte[] buffer = Serialize(i, x);
            Write(buffer, buffer.Length);
        }
        
        private bool rb()
        {
            return 1 == _readBuffer[_readPosition++];
        }

        private byte rx()
        {
            return _readBuffer[_readPosition++];
        }

        private short rh()
        {
            int x = _readBuffer[_readPosition++];
            int y = _readBuffer[_readPosition++];
            return (short)(_isLittleEndian ? ((x & 0xFF) | (y << 8)) : ((x << 8) | (y & 0xFF)));
        }

        private int ri()
        {
            int x = rh();
            int y = rh();
            if (!_isLittleEndian)
            {
                return (x << 16) | (y & 0xFFFF);
            }
            return (x & 0xFFFF) | (y << 16);
        }

        private Guid rg()
        {
            bool oa = _isLittleEndian;
            _isLittleEndian = false;
            int j = ri();
            short h3 = rh();
            short h2 = rh();
            _isLittleEndian = oa;
            return new Guid(j, h3, h2, rx(), rx(), rx(), rx(), rx(), rx(), rx(), rx());
        }

        private long rj()
        {
            int x = ri();
            int y = ri();
            if (!_isLittleEndian)
            {
                return ((long)x << 32) | (y & uint.MaxValue);
            }
            return (x & uint.MaxValue) | ((long)y << 32);
        }

        private float re()
        {
            if (!_isLittleEndian)
            {
                byte c2 = _readBuffer[_readPosition];
                _readBuffer[_readPosition] = _readBuffer[_readPosition + 3];
                _readBuffer[_readPosition + 3] = c2;
                c2 = _readBuffer[_readPosition + 1];
                _readBuffer[_readPosition + 1] = _readBuffer[_readPosition + 2];
                _readBuffer[_readPosition + 2] = c2;
            }
            float result = BitConverter.ToSingle(_readBuffer, _readPosition);
            _readPosition += 4;
            return result;
        }

        private double rf()
        {
            return BitConverter.Int64BitsToDouble(rj());
        }

        private char rc()
        {
            return (char)(_readBuffer[_readPosition++] & 0xFF);
        }

        private string rs()
        {
            int i = _readPosition;
            while (_readBuffer[_readPosition] != 0)
            {
                _readPosition++;
            }
            string @string = e.GetString(_readBuffer, i, _readPosition - i);
            _readPosition++;
            return @string;
        }

        private Date rd()
        {
            return new Date(ri());
        }

        private Minute ru()
        {
            return new Minute(ri());
        }

        private Month rm()
        {
            return new Month(ri());
        }

        private Second rv()
        {
            return new Second(ri());
        }

        private TimeSpan rt()
        {
            int i = ri();
            return new TimeSpan(qn(i) ? KMinInt64 : (10000L * (long)i));
        }

        private DateTime rz()
        {
            double f = rf();
            if (!double.IsInfinity(f))
            {
                return new DateTime(qn(f) ? 0 : clampDT(10000 * (long)Math.Round(86400000.0 * f) + Year2000Ticks),DateTimeKind.Unspecified);
            }
            if (f >= 0.0)
            {
                return KMaxDateTime;
            }
            return KMinDateTime;
        }

        private KTimespan rn()
        {
            return new KTimespan(rj());
        }

        private DateTime rp()
        {
            long i = rj();
            long d = (i < 0) ? ((i + 1) / 100 - 1) : (i / 100);
            return new DateTime((i == KMinInt64) ? 0 : (Year2000Ticks + d),DateTimeKind.Unspecified);
        }

        private object r()
        {
            int i = 0;
            int t = (sbyte)_readBuffer[_readPosition++];
            switch (t)
            {
                case -1:
                    return rb();
                case -2:
                    return rg();
                case -4:
                    return _readBuffer[_readPosition++];
                case -5:
                    return rh();
                case -6:
                    return ri();
                case -7:
                    return rj();
                case -8:
                    return re();
                case -9:
                    return rf();
                case -10:
                    return rc();
                case -11:
                    return rs();
                case -12:
                    return rp();
                case -13:
                    return rm();
                case -14:
                    return rd();
                case -15:
                    return rz();
                case -16:
                    return rn();
                case -17:
                    return ru();
                case -18:
                    return rv();
                case -19:
                    return rt();
                default:
                    {
                        if (t > 99)
                        {
                            if (t == 101 && _readBuffer[_readPosition++] == 0)
                            {
                                return null;
                            }
                            throw new KException("func");
                        }
                        if (t == 99)
                            return new Dict(r(), r());
                        _readPosition++;
                        if (t == 98)
                            return new Flip((Dict)r());
                        int j = ri();
                        switch (t)
                        {
                            case 0:
                                {
                                    object[] L = new object[j];
                                    for (; i < j; i++)
                                        L[i] = r();
                                    return L;
                                }
                            case 1:
                                {
                                    bool[] B = new bool[j];
                                    for (; i < j; i++)
                                        B[i] = rb();
                                    return B;
                                }
                            case 2:
                                {
                                    Guid[] G = new Guid[j];
                                    for (; i < j; i++)
                                        G[i] = rg();
                                    return G;
                                }
                            case 4:
                                {
                                    byte[] G2 = new byte[j];
                                    Buffer.BlockCopy(_readBuffer,_readPosition,G2,0,j);
                                    _readPosition+=j;
                                    return G2;
                                }
                            case 5:
                                {
                                    short[] H = new short[j];
                                    if (_isLittleEndian){
                                       Buffer.BlockCopy(_readBuffer,_readPosition,H,0,2*j);
                                       _readPosition+=(2*j);
                                    }else{
                                        for (; i < j; i++)
                                            H[i] = rh();
                                    }
                                    return H;
                                }
                            case 6:
                                {
                                    int[] I = new int[j];
                                    if (_isLittleEndian){
                                       Buffer.BlockCopy(_readBuffer,_readPosition,I,0,4*j);
                                       _readPosition+=(4*j);     
                                    }else{
                                        for (; i < j; i++)
                                            I[i] = ri();
                                    }
                                    return I;
                                }
                            case 7:
                                {
                                    long[] J = new long[j];
                                    if (_isLittleEndian){
                                       Buffer.BlockCopy(_readBuffer,_readPosition,J,0,8*j);
                                       _readPosition+=(8*j);
                                    }else{
                                        for (; i < j; i++)
                                            J[i] = rj();
                                    }
                                    return J;
                                }
                            case 8:
                                {
                                    float[] E = new float[j];
                                    if (_isLittleEndian){
                                       Buffer.BlockCopy(_readBuffer,_readPosition,E,0,4*j);
                                       _readPosition+=(4*j);
                                    }else{
                                        for (; i < j; i++)
                                            E[i] = re();
                                    }
                                    return E;
                                }
                            case 9:
                                {
                                    double[] F = new double[j];
                                    if (_isLittleEndian){
                                       Buffer.BlockCopy(_readBuffer,_readPosition,F,0,8*j);
                                       _readPosition+=(8*j);
                                    }else{
                                        for (; i < j; i++)
                                            F[i] = rf();
                                    }
                                    return F;
                                }
                            case 10:
                                {
                                    char[] chars = e.GetChars(_readBuffer, _readPosition, j);
                                    _readPosition += j;
                                    return chars;
                                }
                            case 11:
                                {
                                    string[] S = new string[j];
                                    for (; i < j; i++)
                                        S[i] = rs();
                                    return S;
                                }
                            case 12:
                                {
                                    DateTime[] P = new DateTime[j];
                                    for (; i < j; i++)
                                        P[i] = rp();
                                    return P;
                                }
                            case 13:
                                {
                                    Month[] M = new Month[j];
                                    for (; i < j; i++)
                                        M[i] = rm();
                                    return M;
                                }
                            case 14:
                                {
                                    Date[] D = new Date[j];
                                    for (; i < j; i++)
                                        D[i] = rd();
                                    return D;
                                }
                            case 15:
                                {
                                    DateTime[] Z = new DateTime[j];
                                    for (; i < j; i++)
                                        Z[i] = rz();
                                    return Z;
                                }
                            case 16:
                                {
                                    KTimespan[] N = new KTimespan[j];
                                    for (; i < j; i++)
                                        N[i] = rn();
                                    return N;
                                }
                            case 17:
                                {
                                    Minute[] U = new Minute[j];
                                    for (; i < j; i++)
                                        U[i] = ru();
                                    return U;
                                }
                            case 18:
                                {
                                    Second[] V = new Second[j];
                                    for (; i < j; i++)
                                        V[i] = rv();
                                    return V;
                                }
                            case 19:
                                {
                                    TimeSpan[] T = new TimeSpan[j];
                                    for (; i < j; i++)
                                        T[i] = rt();
                                    return T;
                                }
                            default:
                                return null;
                        }
                    }
            }
        }

        private async Task wAsync(int i, object x, CancellationToken cancellationToken)
        {
            byte[] buffer = Serialize(i, x);
            await WriteAsync(buffer, buffer.Length, cancellationToken).ConfigureAwait(false);
        }

        private void read(byte[] b)
        {
            try
            {
                int k = 0;
                int j = b.Length;
                while (true)
                {
                    if (k < j)
                    {
                        int i;
                        if ((i = _clientStream.Read(b, k, Math.Min(_maxBufferSize, j - k))) == 0)
                        {
                            break;
                        }
                        k += i;
                        continue;
                    }
                    return;
                }
                throw new KException("read");
            }
            catch (IOException)
            {
                Close();
                throw;
            }
        }

        private async Task ReadAsync(byte[] b, CancellationToken cancellationToken)
        {
            try
            {
                int k = 0;
                int j = b.Length;
                while (true)
                {
                    if (k < j)
                    {
                        int i;
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
                        if ((i = await _clientStream.ReadAsync(b.AsMemory(k, Math.Min(_maxBufferSize, j - k)),cancellationToken).ConfigureAwait(false)) == 0)
#else
                        if ((i = await _clientStream.ReadAsync(b,k,Math.Min(_maxBufferSize,j-k),cancellationToken).ConfigureAwait(false)) == 0)
#endif
                        {
                            break;
                        }
                        k += i;
                        continue;
                    }
                    return;
                }
                throw new KException("read");
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
        }

        private static int ns(string s)
        {
            int j = s.IndexOf('\0');
            j = ((-1 < j) ? j : s.Length);
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
            return e.GetByteCount(s, 0, j);
#else
            return e.GetBytes(s.Substring(0, j)).Length;
#endif
        }

        private static string i2(int i)
        {
            return $"{i:00}";
        }

        private static long clampDT(long j)
        {
            return Math.Min(Math.Max(j, KMinDateTime.Ticks), KMaxDateTime.Ticks);
        }

        private static int t(object x)
        {
            if (x is bool)
            {
                return -1;
            }
            if (x is Guid)
            {
                return -2;
            }
            if (x is byte)
            {
                return -4;
            }
            if (x is short)
            {
                return -5;
            }
            if (x is int)
            {
                return -6;
            }
            if (x is long)
            {
                return -7;
            }
            if (x is float)
            {
                return -8;
            }
            if (x is double)
            {
                return -9;
            }
            if (x is char)
            {
                return -10;
            }
            if (x is string)
            {
                return -11;
            }
            if (x is DateTime)
            {
                return -12;
            }
            if (x is Month)
            {
                return -13;
            }
            if (x is Date)
            {
                return -14;
            }
            if (x is DateTime)
            {
                return -15;
            }
            if (x is KTimespan)
            {
                return -16;
            }
            if (x is Minute)
            {
                return -17;
            }
            if (x is Second)
            {
                return -18;
            }
            if (x is TimeSpan)
            {
                return -19;
            }
            if (x is bool[])
            {
                return 1;
            }
            if (x is Guid[])
            {
                return 2;
            }
            if (x is byte[])
            {
                return 4;
            }
            if (x is short[])
            {
                return 5;
            }
            if (x is int[])
            {
                return 6;
            }
            if (x is long[])
            {
                return 7;
            }
            if (x is float[])
            {
                return 8;
            }
            if (x is double[])
            {
                return 9;
            }
            if (x is char[])
            {
                return 10;
            }
            if (x is string[])
            {
                return 11;
            }
            if (x is DateTime[])
            {
                return 12;
            }
            if (x is Month[])
            {
                return 13;
            }
            if (x is Date[])
            {
                return 14;
            }

            if (x is KTimespan[])
            {
                return 16;
            }
            if (x is Minute[])
            {
                return 17;
            }
            if (x is Second[])
            {
                return 18;
            }

            if (x is TimeSpan[])
            {
                return 19;
            }
            if (x is Flip)
            {
                return 98;
            }
            if (x is Dict)
            {
                return 99;
            }
            return 0;
        }

        private static int nx(object x)
        {
            int type = c.t(x);
            if (type == 99)
            {
                return 1 + nx(((Dict)x).x) + nx(((Dict)x).y);
            }
            if (type == 98)
            {
                return 3 + nx(((Flip)x).x) + nx(((Flip)x).y);
            }
            if (type < 0)
            {
                if (type != -11)
                {
                    return 1 + NumberOfBytesForType[-type];
                }
                return 2 + ns((string)x);
            }
            int numberOfBytes = 6;
            int numberOfElements = n(x);
            if (type == 0 || type == 11)
            {
                for (int i = 0; i < numberOfElements; i++)
                {
                    numberOfBytes += ((type == 0) ? nx(((object[])x)[i]) : (1 + ns(((string[])x)[i])));
                }
            }
            else
            {
                numberOfBytes += numberOfElements * NumberOfBytesForType[type];
            }
            return numberOfBytes;
        }

        /// <summary>
        /// Represents a KDB+ Date type.
        /// </summary>
        [Serializable]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1716: Allow class name c.Date for backwards compatability")]
        public class Date : IComparable, IComparable<Date>, IEquatable<Date>
        {
            /// <summary>
            /// Initialises a new instance of <see cref="Date"/> using 
            /// a specified int that respresents the value.
            /// </summary>
            /// <param name="x">The value.</param>
            public Date(int x)
            {
                i = x;
            }

            /// <summary>
            /// Initialises a new instance of <see cref="Date"/> using 
            /// a specified long that respresents the value.
            /// </summary>
            /// <param name="x">The value.</param>
            public Date(long x)
            {
                i = (x == 0L) ? KMinInt32 : ((int)(x / 864000000000L) - 730119);
            }

            /// <summary>
            /// Initialises a new instance of <see cref="Date"/> using 
            /// a specified <see cref="DateTime"/> that respresents the value.
            /// </summary>
            /// <param name="z">The value.</param>
            public Date(DateTime z)
                : this(z.Ticks)
            {
            }

            /// <summary>
            /// Gets or sets the value of this KDB+ Date.
            /// </summary>
            public int i
            {
                get;
                set;
            }

            /// <summary>
            /// Converts this KDB+ <see cref="Date"/> into an equivalent 
            /// .NET <see cref="DateTime"/>
            /// </summary>
            /// <returns>
            /// A <see cref="DateTime"/> that is equivalent to the KDB+ Date.
            /// </returns>
            public DateTime DateTime()
            {
                if (i == -2147483647)
                    return KMinDateTime;
                if (i == int.MaxValue)
                    return KMaxDateTime;
                return new DateTime((i == KMinInt32) ? 0 : clampDT(864000000000L * i + Year2000Ticks),DateTimeKind.Unspecified);
            }

            #region Object Overrides
            /// <inheritdoc />
            [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S4136: Equals to remain in Object Override and IEquatable<T> region")]
            public override bool Equals(object obj)
            {
                return Equals(obj as Date);
            }

            /// <inheritdoc />
            public override int GetHashCode()
            {
                return i;
            }

            /// <inheritdoc />
            public override string ToString()
            {
                if (i == KMinInt32)
                    return string.Empty;
                return DateTime().ToString("d", System.Globalization.CultureInfo.InvariantCulture);
            }
            #endregion Object Overrides

            #region IComparable Members
            /// <inheritdoc />
            public int CompareTo(object obj)
            {
                return CompareTo(obj as Date);
            }
            #endregion IComparable Members

            #region IComparable<Date> Members
            /// <inheritdoc />
            public int CompareTo(Date other)
            {
                return other is null?1:i.CompareTo(other.i);
            }
            #endregion IComparable<Date> Members

            #region IEquatable<Date> Members
            /// <inheritdoc />
            public virtual bool Equals(Date other)
            {
                if (other is null)
                {
                    return false;
                }
                if (ReferenceEquals(other, this))
                {
                    return true;
                }
                return i == other.i;
            }
            #endregion IEquatable<Date> Members

            /// <summary>
            /// Determines whether two specified instances of <see cref="Date"/> are equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator ==(Date left, Date right)
            {
                return left is null?right is null:left.Equals(right);
            }

            /// <summary>
            /// Determines whether two specified instances of <see cref="Date"/> are not equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are not equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator !=(Date left, Date right)
            {
                return !(left == right);
            }

            /// <summary>
            /// Determines whether one specified <see cref="Date"/> is less than another specified 
            /// <see cref="Date"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <(Date left, Date right)
            {
                return left is null?!(right is null):left.CompareTo(right) == -1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Date"/> is greater than another specified 
            /// <see cref="Date"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >(Date left, Date right)
            {
                return !(left is null) && left.CompareTo(right) == 1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Date"/> is less than or equal to 
            /// another specified 
            /// <see cref="Date"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <=(Date left, Date right)
            {
                return (left is null) || left.CompareTo(right) <= 0;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Date"/> is greater than or equal to 
            /// another specified 
            /// <see cref="Date"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >=(Date left, Date right)
            {
                return left is null?right is null:left.CompareTo(right) >= 0;
            }
        }

        /// <summary>
        /// Represents a KDB+ Month type.
        /// </summary>
        [Serializable]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class Month : IComparable, IComparable<Month>, IEquatable<Month>
        {
            /// <summary>
            /// Initialises a new instance of <see cref="Month"/> using a specified 
            /// number of months.
            /// </summary>
            /// <param name="x">The number of months since Jan 2000.</param>
            public Month(int x)
            {
                i = x;
            }

            /// <summary>
            /// Gets or sets the number of months since Jan 2000
            /// </summary>
            /// <remarks>
            /// Post-millennium is positive and pre is negative.
            /// </remarks>
            public int i
            {
                get;
                set;
            }

            #region Object Overrides
            /// <inheritdoc />
            [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S4136: Equals to remain in Object Override and IEquatable<T> region")]
            public override bool Equals(object obj)
            {
                return Equals(obj as Month);
            }

            /// <inheritdoc />
            public override int GetHashCode()
            {
                return i;
            }

            /// <inheritdoc />
            public override string ToString()
            {
                int value = 24000 + i;
                int y = value / 12;
                if (i != KMinInt32)
                {
                    return i2(y / 100) + i2(y % 100) + "-" + i2(1 + value % 12);
                }
                return "";
            }
            #endregion Object Overrides

            #region IComparable Members
            /// <inheritdoc />
            public int CompareTo(object obj)
            {
                return CompareTo(obj as Month);
            }
            #endregion IComparable Members

            #region IComparable<Month> Members
            /// <inheritdoc />
            public int CompareTo(Month other)
            {
                return other is null?1:i.CompareTo(other.i);
            }
            #endregion IComparable<Month> Members

            #region IEquatable<Month> Members
            /// <inheritdoc />
            public virtual bool Equals(Month other)
            {
                if (other is null)
                {
                    return false;
                }
                if (ReferenceEquals(other, this))
                {
                    return true;
                }
                return other.i == i;
            }
            #endregion IEquatable<Month> Members

            /// <summary>
            /// Determines whether two specified instances of <see cref="Month"/> are equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator ==(Month left, Month right)
            {
                return left is null?right is null:left.Equals(right);
            }

            /// <summary>
            /// Determines whether two specified instances of <see cref="Month"/> are not equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are not equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator !=(Month left, Month right)
            {
                return !(left == right);
            }

            /// <summary>
            /// Determines whether one specified <see cref="Month"/> is less than another specified 
            /// <see cref="Month"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <(Month left, Month right)
            {
                return left is null?!(right is null):left.CompareTo(right) == -1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Month"/> is greater than another specified 
            /// <see cref="Month"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >(Month left, Month right)
            {
                return !(left is null) && left.CompareTo(right) == 1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Month"/> is less than or equal to 
            /// another specified 
            /// <see cref="Month"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <=(Month left, Month right)
            {
                return (left is null) || left.CompareTo(right) <= 0;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Month"/> is greater than or equal to 
            /// another specified 
            /// <see cref="Month"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >=(Month left, Month right)
            {
                return left is null?right is null:left.CompareTo(right) >= 0;
            }
        }

        /// <summary>
        /// Represents a KDB+ Minute type.
        /// </summary>
        [Serializable]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class Minute : IComparable, IComparable<Minute>, IEquatable<Minute>
        {
            /// <summary>
            /// Initialises a new instance of <see cref="Month"/> using a specified 
            /// number of minutes since midnight.
            /// </summary>
            /// <param name="x">Number of minutes since midnight.</param>
            public Minute(int x)
            {
                i = x;
            }

            /// <summary>
            /// Gets or sets the number of minutes since midnight.
            /// </summary>
            public int i
            {
                get;
                set;
            }

            #region Object Overrides
            /// <inheritdoc />
            [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S4136: Equals to remain in Object Override and IEquatable<T> region")]
            public override bool Equals(object obj)
            {
                return Equals(obj as Minute);
            }

            /// <inheritdoc />
            public override int GetHashCode()
            {
                return i;
            }

            /// <inheritdoc />
            public override string ToString()
            {
                if (i != KMinInt32)
                {
                    return i2(i / 60) + ":" + i2(i % 60);
                }
                return "";
            }
            #endregion Object Overrides

            #region IComparable Members
            ///<inheritdoc />
            public int CompareTo(object obj)
            {
                return CompareTo(obj as Minute);
            }
            #endregion IComparable Members

            #region IComparable<Minute> Members
            ///<inheritdoc />
            public int CompareTo(Minute other)
            {
                return other is null?1:i.CompareTo(other.i);
            }
            #endregion IComparable<Minute> Members

            #region IEquatable<Minute> Members
            ///<inheritdoc />
            public virtual bool Equals(Minute other)
            {
                if (other is null)
                {
                    return false;
                }
                if (ReferenceEquals(other, this))
                {
                    return true;
                }
                return i == other.i;
            }
            #endregion IEquatable<Minute> Members

            /// <summary>
            /// Determines whether two specified instances of <see cref="Minute"/> are equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator ==(Minute left, Minute right)
            {
                return left is null?right is null:left.Equals(right);
            }

            /// <summary>
            /// Determines whether two specified instances of <see cref="Minute"/> are not equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are not equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator !=(Minute left, Minute right)
            {
                return !(left == right);
            }

            /// <summary>
            /// Determines whether one specified <see cref="Minute"/> is less than another specified 
            /// <see cref="Minute"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <(Minute left, Minute right)
            {
                return left is null?!(right is null):left.CompareTo(right) == -1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Minute"/> is greater than another specified 
            /// <see cref="Minute"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >(Minute left, Minute right)
            {
                return !(left is null) && left.CompareTo(right) == 1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Minute"/> is less than or equal to 
            /// another specified <see cref="Minute"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <=(Minute left, Minute right)
            {
                return (left is null) || left.CompareTo(right) <= 0;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Minute"/> is greater than or equal to 
            /// another specified <see cref="Minute"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >=(Minute left, Minute right)
            {
                return left is null?right is null:left.CompareTo(right) >= 0;
            }
        }

        /// <summary>
        /// Represents a KDB+ Second type.
        /// </summary>
        [Serializable]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class Second : IComparable, IComparable<Second>, IEquatable<Second>
        {
            /// <summary>
            /// Initialises a new instance of <see cref="Month"/> using a specified 
            /// number of seconds.
            /// </summary>
            /// <param name="x">The number of seconds since midnight.</param>
            public Second(int x)
            {
                i = x;
            }

            /// <summary>
            /// Gets or sets the number of seconds since midnight.
            /// </summary>
            public int i
            {
                get;
                set;
            }

            #region Object Overrides
            ///<inheritdoc />
            [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S4136: Equals to remain in Object Override and IEquatable<T> region")]
            public override bool Equals(object obj)
            {
                return Equals(obj as Second);
            }

            ///<inheritdoc />
            public override int GetHashCode()
            {
                return i;
            }

            ///<inheritdoc />
            public override string ToString()
            {
                if (i != KMinInt32)
                {
                    return new Minute(i / 60).ToString() + ":" + i2(i % 60);
                }
                return "";
            }
            #endregion Object Overrides

            #region IComparable Members
            /// <inheritdoc />
            public int CompareTo(object obj)
            {
                return CompareTo(obj as Second);
            }
            #endregion IComparable Members

            #region IComparable<Second> Members
            /// <inheritdoc />
            public int CompareTo(Second other)
            {
                return other is null?1:i.CompareTo(other.i);
            }
            #endregion IComparable<Second> Members

            #region IEquatable<Second> Members
            /// <inheritdoc />
            public virtual bool Equals(Second other)
            {
                if (other is null)
                {
                    return false;
                }
                if (ReferenceEquals(other, this))
                {
                    return true;
                }
                return i == other.i;
            }
            #endregion IEquatable<Second> Members

            /// <summary>
            /// Determines whether two specified instances of <see cref="Second"/> are equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator ==(Second left, Second right)
            {
                return left is null?right is null:left.Equals(right);
            }

            /// <summary>
            /// Determines whether two specified instances of <see cref="Second"/> are not equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are not equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator !=(Second left, Second right)
            {
                return !(left == right);
            }

            /// <summary>
            /// Determines whether one specified <see cref="Second"/> is less than another specified 
            /// <see cref="Second"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <(Second left, Second right)
            {
                return left is null?!(right is null):left.CompareTo(right) == -1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Second"/> is greater than another specified 
            /// <see cref="Second"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >(Second left, Second right)
            {
                return !(left is null) && left.CompareTo(right) == 1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Second"/> is less than or equal to 
            /// another specified <see cref="Second"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <=(Second left, Second right)
            {
                return (left is null) || left.CompareTo(right) <= 0;
            }

            /// <summary>
            /// Determines whether one specified <see cref="Second"/> is greater than or equal to 
            /// another specified <see cref="Second"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >=(Second left, Second right)
            {
                return left is null?right is null:left.CompareTo(right) >= 0;
            }
        }

        /// <summary>
        /// Represents a KDB+ TimeSpan type.
        /// </summary>
        [Serializable]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class KTimespan : IComparable, IComparable<KTimespan>, IEquatable<KTimespan>
        {
            /// <summary>
            /// Initialises a new instance of <see cref="KTimespan"/> using a specified 
            /// number of nanoseconds.
            /// </summary>
            /// <param name="x">Number of nanoseconds since midnight.</param>
            public KTimespan(long x)
            {
                t = new TimeSpan((x == KMinInt64) ? KMinInt64 : (x / 100));
            }

            /// <summary>
            /// Gets or sets the .NET <see cref="TimeSpan"/>.
            /// </summary>
            public TimeSpan t
            {
                get;
                set;
            }

            #region Object Overrides
            /// <inheritdoc />
            [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S4136: Equals to remain in Object Override and IEquatable<T> region")]
            public override bool Equals(object obj)
            {
                return Equals(obj as KTimespan);
            }

            /// <inheritdoc />
            public override int GetHashCode()
            {
                return t.GetHashCode();
            }

            /// <inheritdoc />
            public override string ToString()
            {
                return qn(t)?"":t.ToString();
            }
            #endregion Object Overrides

            #region IComparable Members
            /// <inheritdoc />
            public int CompareTo(object obj)
            {
                return CompareTo(obj as KTimespan);
            }
            #endregion IComparable Members

            #region IComparable<KTimespan> Members
            /// <inheritdoc />
            public int CompareTo(KTimespan other)
            {
                return other is null?1:t.CompareTo(other.t);
            }
            #endregion IComparable<KTimespan> Members

            #region IEquatable<KTimespan> Members
            ///<inheritdoc />
            public virtual bool Equals(KTimespan other)
            {
                if (other is null)
                {
                    return false;
                }
                if (ReferenceEquals(other, this))
                {
                    return true;
                }
                return t.Ticks == other.t.Ticks;
            }
            #endregion IEquatable<KTimespan> Members

            /// <summary>
            /// Determines whether two specified instances of <see cref="KTimespan"/> are equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator ==(KTimespan left, KTimespan right)
            {
                return left is null?right is null:left.Equals(right);
            }

            /// <summary>
            /// Determines whether two specified instances of <see cref="KTimespan"/> are not equal.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if instances are not equal; otherwise <c>false</c>.
            /// </returns>
            public static bool operator !=(KTimespan left, KTimespan right)
            {
                return !(left == right);
            }

            /// <summary>
            /// Determines whether one specified <see cref="KTimespan"/> is less than another specified 
            /// <see cref="KTimespan"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <(KTimespan left, KTimespan right)
            {
                return left is null?!(right is null):left.CompareTo(right) == -1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="KTimespan"/> is greater than another specified 
            /// <see cref="KTimespan"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >(KTimespan left, KTimespan right)
            {
                return !(left is null) && left.CompareTo(right) == 1;
            }

            /// <summary>
            /// Determines whether one specified <see cref="KTimespan"/> is less than or equal to 
            /// another specified <see cref="KTimespan"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is less than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator <=(KTimespan left, KTimespan right)
            {
                return (left is null) || left.CompareTo(right) <= 0;
            }

            /// <summary>
            /// Determines whether one specified <see cref="KTimespan"/> is greater than or equal to 
            /// another specified <see cref="KTimespan"/>.
            /// </summary>
            /// <param name="left">The first instance.</param>
            /// <param name="right">The second instance.</param>
            /// <returns>
            /// <c>true</c> if left instance is greater than or equal to right instance; otherwise <c>false</c>.
            /// </returns>
            public static bool operator >=(KTimespan left, KTimespan right)
            {
                return left is null?right is null:left.CompareTo(right) >= 0;
            }
        }

        /// <summary>
        /// Represents a KDB+ dictionary type.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class Dict
        {
            /// <summary>
            /// Initialises a new instance of <see cref="Dict"/>
            /// </summary>
            /// <param name="X">Keys to store. Should be an array type when using multiple values.</param>
            /// <param name="Y">
            /// Values to store. Index of each value should match the corresponding associated key.
            /// Should be an array type when using multiple values.
            /// </param>
            /// <exception cref="ArgumentNullException"><paramref name="X"/> or <paramref name="Y"/> was null.</exception>
            public Dict(object X, object Y)
            {
                if (X == null)
                {
                    throw new ArgumentNullException(nameof(X));
                }
                if (Y == null)
                {
                    throw new ArgumentNullException(nameof(Y));
                }
                x = X;
                y = Y;
            }

            /// <summary>
            /// Gets or sets the <see cref="Dict"/> keys.
            /// </summary>
            public object x { get; set; }

            /// <summary>
            /// Gets or sets the <see cref="Dict"/> values.
            /// </summary>
            public object y { get; set; }
        }

        /// <summary>
        /// Represents a KDB+ table type.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "CA1034: Allow nested class for backwards compatability")]
        public class Flip
        {
            /// <summary>
            /// Initialises a new instance of <see cref="c.Flip"/> using a specified 
            /// <see cref="c.Dict"/>.
            /// </summary>
            /// <param name="X">The <see cref="c.Dict"/>.</param>
            /// <exception cref="ArgumentNullException"><paramref name="X"/> was null.</exception>
            public Flip(Dict X)
            {
                if (X == null)
                {
                    throw new ArgumentNullException(nameof(X));
                }
                x = (string[])X.x;
                y = (object[])X.y;
            }
#pragma warning disable CA1819
            /// <summary>
            /// Gets or sets the array of column names
            /// </summary>
            public string[] x { get; set; }

            /// <summary>
            /// Gets or sets the array of column values.
            /// </summary>
            public object[] y { get; set; }
#pragma warning restore CA1819
            /// <summary>
            /// Gets the column values given the column name.
            /// </summary>
            /// <param name="s">The column name.</param>
            /// <returns>
            /// The value(s) associated with the column name which can be casted to an array of objects.
            /// </returns>
            /// <exception cref="IndexOutOfRangeException"><paramref name="s"/> column name was not found.</exception>
            public object at(string s)
            {
                return y[Array.IndexOf(x, s)];
            }
        }

    }
}
