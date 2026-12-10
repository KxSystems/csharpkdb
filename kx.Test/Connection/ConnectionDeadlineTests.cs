using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using kx.Test.TestUtils;
using NUnit.Framework;

namespace kx.Test.Connection
{
    [TestFixture]
    public class ConnectionDeadlineTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
        private TcpListener listener;
        private int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        [SetUp]
        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
        }

        [TearDown]
        public void Stop() => listener.Stop();

        private static T Finish<T>(Task<T> task)
        {
            Assert.AreSame(task, Task.WhenAny(task, Task.Delay(Guard)).GetAwaiter().GetResult(),
                "The operation exceeded the test guard.");
            return task.GetAwaiter().GetResult();
        }

        private TcpClient Accept()
        {
            var peer = Finish(listener.AcceptTcpClientAsync());
            peer.ReceiveTimeout = (int)Guard.TotalMilliseconds;
            return peer;
        }

        private static void ReadLogin(NetworkStream stream, string user)
        {
            foreach (byte expected in Encoding.ASCII.GetBytes(user + "\u0003\0"))
                Assert.AreEqual((int)expected, stream.ReadByte());
        }

        private static void AssertDisconnected(NetworkStream stream)
        {
            try
            {
                Assert.AreEqual(-1, stream.ReadByte());
            }
            catch (IOException error) when (error.InnerException is SocketException socket &&
                socket.SocketErrorCode == SocketError.ConnectionReset)
            {
                // The OS can report an abortive close as a reset.
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StalledLoginClosesSocket(bool sync)
        {
            var timeout = TimeSpan.FromSeconds(1);
            var attempt = sync
                ? Task.Run(() => c.Connect("127.0.0.1", Port, "user", timeout))
                : c.ConnectAsync("127.0.0.1", Port, "user", timeout);

            using (var peer = Accept())
            {
                var stream = peer.GetStream();
                ReadLogin(stream, "user");
                Assert.Throws<TimeoutException>(() => Finish(attempt));
                AssertDisconnected(stream);
            }
        }

        [Test]
        public void CancelDuringLoginPreservesCallerTokenAndClosesSocket()
        {
            using (var cancel = new CancellationTokenSource())
            {
                var attempt = c.ConnectAsync("localhost", Port, "user", Timeout.InfiniteTimeSpan,
                    cancellationToken: cancel.Token);
                using (var peer = Accept())
                {
                    var stream = peer.GetStream();
                    ReadLogin(stream, "user");
                    cancel.Cancel();
                    var error = Assert.Catch<OperationCanceledException>(() => Finish(attempt));
                    Assert.AreEqual(cancel.Token, error.CancellationToken);
                    AssertDisconnected(stream);
                }
            }
        }

        [Test]
        public async Task SetupDeadlineAndTokenDoNotAffectEstablishedConnection()
        {
            using (var cancel = new CancellationTokenSource())
            {
                var timeout = TimeSpan.FromSeconds(1);
                var attempt = c.ConnectAsync("localhost", Port, timeout, cancel.Token);
                using (var peer = Accept())
                {
                    var stream = peer.GetStream();
                    ReadLogin(stream, Environment.UserName);
                    stream.WriteByte(3);
                    using (var connection = Finish(attempt))
                    {
#if NET8_0_OR_GREATER
                        await cancel.CancelAsync();
#else
                        cancel.Cancel();
#endif
                        await Task.Delay(timeout + TimeSpan.FromMilliseconds(100));
                        using (var codec = new c(3))
                        {
                            var reply = codec.Serialize(2, 42);
#if NETCOREAPP3_1_OR_GREATER
                            await stream.WriteAsync(reply.AsMemory(), CancellationToken.None);
#else
                            await stream.WriteAsync(reply, 0, reply.Length, CancellationToken.None);
#endif
                        }
                        Assert.AreEqual(42, Finish(connection.kAsync()));
                    }
                }
            }
        }

        [Test]
        public void ServerClosingDuringLoginPreservesAccessError()
        {
            var attempt = c.ConnectAsync("localhost", Port, "user", Guard);
            using (var peer = Accept())
                ReadLogin(peer.GetStream(), "user");
            Assert.AreEqual("access", Assert.Throws<KException>(() => Finish(attempt)).Message);
        }

        [Test]
        public void StalledTlsHandshakeTimesOut()
        {
            var attempt = c.ConnectAsync("127.0.0.1", Port, "user", TimeSpan.FromSeconds(2),
                tlsOptions: KdbTls.Default("localhost"));
            using (var peer = Accept())
            {
                // TLS record type 22 identifies the client's handshake.
                Assert.AreEqual(22, peer.GetStream().ReadByte());
                Assert.Throws<TimeoutException>(() => Finish(attempt));
            }
        }

        [Test]
        public void InvalidTimeoutsAreRejectedBeforeConnecting()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                c.Connect("localhost", Port, TimeSpan.FromTicks(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                c.Connect("localhost", Port, TimeSpan.FromMilliseconds((long)int.MaxValue + 1)));
            Assert.Throws<TimeoutException>(() => c.Connect("localhost", Port, TimeSpan.Zero));
            Assert.Catch<OperationCanceledException>(() =>
                c.Connect("localhost", Port, Guard, new CancellationToken(true)));
            Assert.IsFalse(listener.Pending());
        }

        [Test]
        public void RefusedConnectionPreservesSocketError()
        {
            // Bound but not listening; another process cannot take over the port.
            using (var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                int port = ((IPEndPoint)reserved.LocalEndPoint).Port;
                var error = Assert.Catch<SocketException>(() => c.Connect("127.0.0.1", port, Guard));
                Assert.AreEqual(SocketError.ConnectionRefused, error.SocketErrorCode);
            }
        }

#if NETCOREAPP3_1_OR_GREATER
        [Test]
        public void FactoryCompletesTlsLogin()
        {
            using (var server = new TestableTlsServer())
            using (var connection = c.Connect("localhost", server.Port, "user", Guard, tlsOptions: KdbTls.Insecure("localhost")))
            {
                Assert.IsNotNull(connection);
            }
        }

        [Test]
        public void FactoryPreservesCertificateRejection()
        {
            using (var server = new TestableTlsServer(allowClientRejection: true))
            {
                Exception error = Assert.Catch(() => c.Connect("localhost", server.Port, "user", Guard,
                    tlsOptions: KdbTls.Default("localhost")));
                Assert.IsTrue(error is System.Security.Authentication.AuthenticationException || error is IOException);
            }
        }

        [Test]
        public void CancellationReturnsWhileCertificateCallbackIsStillRunning()
        {
            using (var server = new TestableTlsServer(allowClientRejection: true))
            using (var cancel = new CancellationTokenSource())
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var exited = new ManualResetEventSlim())
            {
                var options = KdbTls.Default("localhost");
                options.RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                {
                    entered.Set();
                    try { return release.Wait(Guard); }
                    finally { exited.Set(); }
                };
                var attempt = c.ConnectAsync("localhost", server.Port, "user", Timeout.InfiniteTimeSpan,
                    tlsOptions: options, cancellationToken: cancel.Token);
                Assert.IsTrue(entered.Wait(Guard));
                try
                {
                    cancel.Cancel();
                    Assert.Catch<OperationCanceledException>(() => Finish(attempt));
                    Assert.IsFalse(exited.IsSet);
                }
                finally
                {
                    release.Set();
                    Assert.IsTrue(exited.Wait(Guard));
                }
            }
        }

        [Test]
        public void FactoryCompletesUnixSocketLogin()
        {
#if NET8_0_OR_GREATER
            if (!Socket.OSSupportsUnixDomainSockets)
                Assert.Ignore("Unix-domain sockets are unavailable.");
#endif
            using (var server = new TestableUnixDomainSocketServer())
            using (var connection = c.Connect(server.SocketPath, "user", Guard))
            {
                Assert.IsNotNull(connection);
            }
        }
#else
        [Test]
        public void UnixSocketFactoryReportsUnsupportedTarget()
        {
            Assert.Throws<PlatformNotSupportedException>(() => c.Connect("/tmp/unused", "user", Guard));
        }
#endif
    }
}
