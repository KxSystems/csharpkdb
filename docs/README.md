# C&#035; interface to kdb+


The C\# interface to kdb+ is implemented in the `c` class, which implements the protocol to interact with a kdb+ server. 
The interface closely resembles that for [interfacing with Java](https://github.com/javakdb).

## Connecting to kdb+

### Connecting using TCP

Instances may be constructed with one of the following constructors:

signature                                                     | notes                                                                                                                                    
---------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------
`public c(string host, int port, string usernameAndPassword)` | Throws `Exception("access")` if access is denied by the q server. The username and password should be of the format username:password 
`public c(string host, int port)`                             | Throws `Exception("access")` if access is denied by the q server. Uses `Environment.!UserName` as the login name and password             

It is important to close the `c` object explicitly, via the `Close` method, when we are finished with the connection to a kdb+ server.

The class provides a number of other features explored in the following sections.

#### Connecting using IPv6

Connections default to using IPv4. Passing `IpVersionPreference` to the constructor can be used to specify whether IPv6 should be used. The DualStack option create a dual socket so both IPv4 and IPv6 will be tried on a connection, if the operating system supports it.

### Connection timeouts and cancellation

Use `c.ConnectAsync` when the caller needs to stay responsive while opening a connection.
The timeout covers hostname resolution, socket connection, optional TLS authentication, sending the
kdb+ credentials, and waiting for the server's one-byte capability reply. All stages share one
time budget. A successful call returns a logged-in connection.

```csharp
using (var connection = await c.ConnectAsync("localhost", 5001, "user:password",
    timeout: TimeSpan.FromSeconds(5), cancellationToken: stoppingToken))
{
    object result = await connection.kAsync("2+2");
}
```

`stoppingToken` is a `System.Threading.CancellationToken` supplied by your application.
Omit it when only a deadline is needed. For a synchronous caller, `c.Connect` accepts the
same arguments and blocks until login completes, the attempt fails, or cancellation is requested.

```csharp
using (var connection = c.Connect("localhost", 5001, TimeSpan.FromSeconds(5)))
{
    object result = connection.k("2+2");
}
```

The host/port overload without credentials uses `Environment.UserName`. The overload with explicit
credentials also accepts `maxBufferSize`, `tlsOptions` (for example, `KdbTls.Default("db.example.com")`),
and `ipVersionPreference`. TCP defaults to IPv4. On supported targets the Unix-domain socket overload
takes a file path and credentials, for example
`await c.ConnectAsync("/tmp/kx.5001", "user:password", TimeSpan.FromSeconds(5))`.

| Condition | Result |
| --- | --- |
| The deadline expires before login completes | The socket is closed and the caller receives `TimeoutException`. |
| The application's token is cancelled during setup | The socket is closed and the caller receives `OperationCanceledException` carrying that token. |
| A connection, TLS, or kdb+ login error occurs first | The original exception is propagated, including `KException("access")` when the server closes without a capability reply. |
| Login succeeds | The library stops the timer and unregisters the setup token. Later queries use their own I/O settings. |

`TimeSpan.Zero` expires immediately. Use `System.Threading.Timeout.InfiniteTimeSpan` for cancellation
without a deadline. Other negative values and values above `Int32.MaxValue` milliseconds throw
`ArgumentOutOfRangeException`. Existing constructors continue to connect synchronously with their original
timeout behaviour. An OS name lookup or a caller-provided certificate callback already in progress may
finish after cancellation. The attempt cannot subsequently return a usable connection.

### Connecting using UDS (Unix Domain Sockets)

As an alternative to the standard TCP connection, kdb+ can use UDS. See [here](https://code.kx.com/q/basics/listening-port/#unix-domain-socket) for details.

UDS requires support on the underlying Operating System and the client/server residing on same machine.

Example of client connection when kdb+ listening on 5001:

```c#
connection = new c("/tmp/kx.5001","username:password");
```
API and runtime support is listed [here](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.unixdomainsocketendpoint?view=net-10.0#applies-to), otherwise a `PlatformNotSupportedException` will occur when trying to create a connection of this type.

## Maximum Message Size

The maximum transmissible message size is 2GB due to a limitation with the maximum array size in C\#, therefore [capability 3](https://code.kx.com/q/basics/ipc/#handshake) will be used within the kdb+ handshake.

## Utility class for q types

Within the `c` class are a number of utility classes provided which match the available types in q that do not map directly to standard classes such as Integer. 
In general these classes have all their fields declared with public access, and several provide custom `toString()` methods to decode the data payload.

| class  | members                    | methods                          | notes                                                                                                     |
|--------|----------------------------|----------------------------------|-----------------------------------------------------------------------------------------------------------|
| Dict   | object x; object y         | `int find(string[] x, string y)` |                                                                                                           |
| Flip   | string\[\] x, object\[\] y | `public object at(string s)`     |                                                                                                           |
| Month  | int i                      | `string ToString()`              | Provides `ToString()` to decode the i field                                                                 |
| Minute | int i                      | `string ToString()`              | Provides `ToString()` to decode the i field                                                                 |
| Second | int i                      | `string ToString()`              | Provides `ToString()` to decode the i field                                                                 |
| Date   | int i                      | `string ToString()`              | Provides `ToString()` to decode the i field. Provides constructors which decode from int, long and DateTime |


## Creating null values

For each type character, we can get a reference to a null q value by indexing into the NU Object array using the `NULL` utility method. 
Note that the q null values are not the same as C\#’s null.

An example of creating an object array containing two null q integers:

```c#
#!text/x-c++src
object[] twoNullIntegers = {NULL('i'), NULL('i')};
```

The q null values are mapped to C\# values according to the following table:

q type    | q null accessor | C\# null 
----------|-------------|----------------------------
Boolean   | `NULL('b')` | `false`                    
Guid      | `NULL('g')` | `Guid.Empty`               
Byte      | `NULL('x')` | `(byte)0`                  
Short     | `NULL('h')` | `Int16.MinValue`           
Integer   | `NULL('i')` | `Int32.MinValue`           
Long      | `NULL('j')` | `Int64.MinValue`           
Float     | `NULL('e')` | `(Single)Double.NaN`       
Double    | `NULL('f')` | `Double.NaN`               
Character | `NULL('c')` | `' '`                      
Symbol    | `NULL('s')` | `""`                       
Timestamp | `NULL('p')` | `System.DateTime(0)`              
Month     | `NULL('m')` | `c.Month(Int32.MinValue)`   
Date      | `NULL('d')` | `c.Date(Int32.MinValue)`    
DateTime  | `NULL('z')` | `(depreciated in favour of Timestamp)`              
TimeSpan  | `NULL('n')` | `c.KTimespan(Int64.MinValue)`
Minute    | `NULL('u')` | `c.Minute(Int32.MinValue)`  
Second    | `NULL('v')` | `c.Second(Int32.MinValue)`  
Time      | `NULL('t')` | `TimeSpan(Int64.MinValue)`

We can check whether a given Object x is a q null using the `c` utility method:

```c#
#!text/x-c++src
public static bool qn(object x);
```


## Q types of C\# objects

The following sections list the mapping of C\# types to [q data types](https://code.kx.com/q/basics/datatypes/).

The datetime datatype (15) is deprecated in favour of the 8-byte timestamp datatype (12). 
If such compatibility is required, this can be handled by various methods such as casting the resulting timestamp to a datetime on the server side.

The default return value for all other objects is 0.

### Atoms

For reference, internally, types are mapped as follows for atoms:

| C\# object type | q type |  q type number |
|-----------------|--------| ---------------|
| bool            | bool   | -1             |
| Guid            | guid   | -2             |
| byte            | byte   | -4             |
| short           | short  | -5             |
| int             | int    | -6             |
| long            | long   | -7             |
| float           | real   | -8             |
| double          | float  | -9             |
| char            | char   | -10            |
| string          | symbol | -11            |
| DateTime        | timestamp | -12         |
| c.Month         | month | -13             |
| c.Date          | date  | -14             |
| (depreciated in favour of C# DateTime mapping to timestamp)  | datetime | -15          |
| c.KTimespan       | timespan | -16          |
| c.Minute        | minute | -17            |
| c.Second        | second | -18            |
| TimeSpan        | time   | -19            |

### Vectors

C\# object type | q type number
----------------|--------------
object\[\]      | 0            
bool\[\]        | 1            
byte\[\]        | 4            
short\[\]       | 5            
int\[\]         | 6            
long\[\]        | 7            
float\[\]       | 8            
double\[\]      | 9            
char\[\]        | 10           
String\[\]      | 11           
DateTime\[\]  | 12           
c.Month\[\]       | 13           
c.Date\[\]        | 14           
(depreciated in favour of DateTime)  | 15           
c.KTimeSpan\[\]  | 16           
c.Minute\[\]      | 17           
c.Second\[\]      | 18           
TimeSpan\[\]  | 19           

### Complex Data

C\# object type | q type |  q type number
----------------|--------|--------------
Flip            | table  | 98
Dict            | dictionary |  99


## Interacting with kdb+ via an open `c` instance

### Synchronous I/O

Interacting with the kdb+ server is very simple. 
You must make a basic choice between sending a message to the server where you expect no answer, 
or will check later for an answer.

In the first case, where we will not wait for a response, use the `ks` method on a `c` instance:

```c#
public void ks(String s)
public void ks(String s,Object x)
public void ks(String s,Object x,Object y)
```

Alternatively, should we expect an immediate response, use the `k` method:

```c#
public object k(object x)
public object k(string s)
public object k(string s,object x)
public object k(string s,object x,object y)
public object k(string s,object x,object y,object z)
```

The parameters to methods `k` and `ks`, and its result, are arbitrarily-nested arrays (Integer, Double, int\[\], DateTime, etc). 
If you need to pass more than 3 arguments, you should put them in list(s).

As a special case of the `k` method, we may receive a message from the server without sending any message as an argument:

```c#
public object k()
```

#### Synchronous I/O send and receive timeouts

The time allowed for synchronous socket I/O can be configured in milliseconds using `SendTimeout` and `ReceiveTimeout`:

```c#
using (var connection = new c("localhost", 5000))
{
    connection.SendTimeout = 5000;
    connection.ReceiveTimeout = 10000;

    object result = connection.k("select from trade");
}
```

A value of zero, which is the default, means that no timeout is applied.
These properties configure the underlying socket and apply to synchronous reads and writes performed by methods such as `k`, `ks`, `kn`, and `kr`.
They can be used with TCP and Unix-domain socket connections.

If a synchronous read or write times out, the stream reports an `IOException`.
The connection is closed before the exception is rethrown because the q IPC message may have been only partially sent or received and the connection can no longer be reused safely.

Use [connection timeouts and cancellation](#connection-timeouts-and-cancellation) to limit the time spent establishing the connection and logging in.

### Asynchronous I/O

The `c` class also provides methods that return `Task` or `Task<object>`. These are an alternative to the `ks` and `k` methods.

These methods use asynchronous stream I/O so that the calling thread is not blocked while data is being sent to, or received from, kdb+. 
This is useful in applications such as GUI programs and servers, where blocking a thread while waiting for network I/O would reduce responsiveness or scalability.

The returned task represents completion of the I/O operation. It should normally be awaited so that the operation completes and any exception reported by the method is observed:

```c#
await connection.ksAsync("show", "hello");

object message = await connection.kAsync();
```

`Task` means that the operation has no result, whereas `Task<object>` produces the deserialized q value when awaited. 

The asynchronous methods correspond to the following IPC operations:

| Method | Operation |
|--------|-----------|
| `ksAsync(...)` | Sends an `asynchronous` IPC message. It waits for the send to complete, but q does not send a response. |
| `knAsync(object)` | Sends a `synchronous` IPC request, but does not read its response. Use `kAsync()` to read the response. |
| `kAsync()` | Waits asynchronously for the next incoming IPC message and returns its deserialized value. It does not send a request. |
| `k0Async()` | Reads and validates the next IPC message and prepares it for deserialization. It does not return the message value; most callers should use `kAsync()` instead. |
| `krAsync(object)` | Sends an IPC response message while processing an incoming synchronous request. |

For example, a synchronous request and its response can be handled asynchronously as follows:

```c#
await connection.knAsync("2 + 3".ToCharArray());
// can do something else
object result = await connection.kAsync();
```

Asynchronous I/O does not cause q to execute a request in parallel and does not make a `c` instance safe for concurrent use. 
Do not interleave reads and writes for multiple request/response exchanges on the same connection, because a response could be associated with the wrong request. 
Use a separate connection for each concurrently active exchange, or serialize access to a shared connection.

#### Asynchronous I/O cancellation (send and receive timeouts)

The asynchronous methods also have overloads that accept a `CancellationToken`:

```c#
using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
{
    await connection.knAsync("2 + 3".ToCharArray(), cancellation.Token);
    object result = await connection.kAsync(cancellation.Token);
}
```

Cancellation-token overloads are available for `kAsync`, `k0Async`, every `ksAsync` overload, `knAsync`, and `krAsync`.
The existing overloads remain available and behave as though `CancellationToken.None` was supplied.

`SendTimeout` and `ReceiveTimeout` apply only to synchronous I/O; they do not impose a deadline on `ReadAsync` or `WriteAsync`.
Use a `CancellationTokenSource`, optionally with `CancelAfter` or a `TimeSpan` timeout, to place a deadline on an asynchronous exchange.

If cancellation interrupts an asynchronous read or write, the connection is closed before `OperationCanceledException` is rethrown.
Do not reuse that connection: cancellation may have interrupted a partially transmitted or partially received q IPC message.

## Accessing items of arrays

We can access elements using the `at` method:

```c#
public static object at(object x,int i) // Returns the object at x\[i\] or null 
```

and set them with `set`:

```c#
public static void set(object x,int i,object y) // Set x\[i\] to y, or the appropriate q null value if y is null 
```


## Bulk transfers

A kdb+tick feed handler can send one record at a time, like this

```c#
#!text/x-c++src
Object[] row = {"ibm", new Double(93.5), new Integer(300)};
c.ks(".u.upd", "trade", row);
```

or send many records at a time:

```c#
#!text/x-c++src
int n = 100;
Object[] rows = {new String[n], new double[n], new int[n]};
for(int i=0; i<n ; i++) {
   rows[0][i] = ...;
   ...
}
c.ks(".u.upd", "trade", rows);
```

This example assumes rows with three fields, symbol, price and size.


## Exceptions

The `c` class throws exceptions of C\# class Exceptions both for typical socket read/write reasons and in higher level cases; 
that is, errors at the q level rather than the Socket level.

## SSL/TLS Connections

SSL/TLS connections can be customized by use of the `KdbTlsOptions` class. A helper class `KdbTls` exists for commonly used settings, which can  produce a `KdbTlsOptions`. For full flexibility `KdbTlsOptions` can be used directly.
To gain an understanding on the use of SSL/TLS, its useful to consult the following resources:

* [`TLS/SSL best practices`](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-best-practices)
* [`SslStream class`](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslstream?view=net-8.0)
* [`SslStream.authenticateasclient`](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslstream.beginauthenticateasclient?view=net-8.0#system-net-security-sslstream-beginauthenticateasclient(system-string-system-security-cryptography-x509certificates-x509certificatecollection-system-security-authentication-sslprotocols-system-boolean-system-asynccallback-system-object)))
* [`Using SSL/TLS with KDB+`](https://code.kx.com/q/kb/ssl/)

### SSL/TLS Examples

#### Connecting with host/ip verification

Connects and checks host/ip on the server cert (i.e. the server certicate has been issues to the host/ip you are connecting to)

```
var conn = new c(host, port, usernamePassword, 65536, true);
```

#### Connecting without hostname verification

To connect without hostname verification but reject other validation failures (such as untrusted private-CA certs).

```c#
var conn = new c(host, port, usernamePassword, 65536, KdbTls.IgnoreHostnameMismatch(host));
```

Connection errors for untrusted server certs recieved by the client can be prevented by installing the server cert to the client OS trust store as a trusted root.

For example, on Ubuntu/Debian

```bash
sudo apt-get install -y ca-certificates
sudo cp ca-cert.pem /usr/local/share/ca-certificates/foobar-ca.crt
sudo update-ca-certificates
```

Please consult your OS for details on adding trusted certs.

#### Connecting without hostname verification and cert chain errors

Tolerate hostname mismatch and chain errors example:

```c#
var conn = new c(host, port, usernamePassword, 65536, new KdbTlsOptions {
        Enabled = true,
        TargetHost = targetHost,
        RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
        {
            if (certificate == null)
            {
                return false;
            }

            var cert2 = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
            var actualThumbprint = cert2.Thumbprint?.Replace(" ", "");
            var expected = expectedThumbprint?.Replace(" ", "");

            if (!string.Equals(actualThumbprint, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var allowedErrors = SslPolicyErrors.None;

            if (ignoreHostnameMismatch)
            {
                allowedErrors |= SslPolicyErrors.RemoteCertificateNameMismatch;
            }

            allowedErrors |= SslPolicyErrors.RemoteCertificateChainErrors;

            return (errors & ~allowedErrors) == SslPolicyErrors.None;
    })
```

#### Client side key and cert

If you wish to provide a client side private key and cert to the server, the following demonstrates this:

```c#
using System.IO;
using System.Security.Cryptography.X509Certificates;

var certPem = File.ReadAllText("client-cert.pem");
var keyPem = File.ReadAllText("client-private-key.pem");

var clientCert = X509Certificate2.CreateFromPem(certPem, keyPem);

var tls = new KdbTlsOptions
{
    Enabled = true,
    TargetHost = host
};

tls.ClientCertificates.Add(clientCert);

var conn = new c(host, port, usernamePassword, 65536, tls);
```

## Examples

### Simple query

This connects to a q process, creates a table to query, selects all rows from that table and prints the output as CSV to the console.

```c#
using System;
using System.IO;
using System.Net.Sockets;
using kx;

public class Query{
  public static void Main(string[]args){
    c c=new c("localhost",5001,"username:password");
    c.ks("mytable:([]sym:10?`1;time:.z.p+til 10;price:10?100.;size:10?1000)"); // create example table using async msg (c.ks)
    Object result=c.k("select from mytable"); // query the table using a sync msg (c.k)
    // A flip is a table. A keyed table is a dictionary where the key and value are both flips.
    c.Flip flip=c.td(result); // if the result set is a keyed table, this removes the key. 
    int nRows=c.n(flip.y[0]); // flip.y is an array of columns. Get the number of rows from the first column.
    int nColumns=c.n(flip.x); // flip.x is an array of column names
    Console.WriteLine("Number of columns: "+c.n(flip.x));
    Console.WriteLine("Number of rows:    "+nRows);
    for(int column=0;column<nColumns;column++)
      System.Console.Write((column>0?",":"")+flip.x[column]);
    System.Console.WriteLine();
    for(int row=0;row<nRows;row++){
      for(int column=0;column<nColumns;column++)
        System.Console.Write((column>0?",":"")+c.at(flip.y[column],row)); // c.at extracts the cell from column,row.
      System.Console.WriteLine();
    }
    c.Close();
  }
}
```


### Simple insert

This connects to a q process, creates a table to insert into, and then inserts a single row to that table.

```c#
using System;
using System.IO;
using System.Net.Sockets;
using kx;
public class Insert{
  public static void Main(string[]args){
    c c=new c("localhost",5001,"username:password");
    c.ks("mytrade:([]time:();sym:();price:();size:())"); // create an empty dummy table which we will insert into
    object[]x=new object[4];
    x[0]=DateTime.Now.TimeOfDay;
    x[1]="abc";
    x[2]=(double)93.5;
    x[3]=300;
    c.k("insert","mytrade",x);
    c.Close();
  }
}
```


### Simple bulk insert

This connects to a q process, creates a table to insert into, and then inserts 1024 rows to that table.

```c#
using System;
using System.IO;
using System.Net.Sockets;
using kx;
public class BulkInsert{
  public static void Main(string[]args){
    Random rnd=new Random();
    string[] syms=new string[]{"abc","def","ghi","jki"};
    c c=new c("localhost",5001,"username:password");
    c.ks("mytrade:([]time:();sym:();price:();size:())");
    object[]x=new object[4];
    System.TimeSpan[] time=new System.TimeSpan[1024];
    string[]sym=new string[1024];
    double[]price=new double[1024];
    int[]size=new int[1024];
    for(int i=0;i<1024;i++){
      time[i]=DateTime.Now.TimeOfDay;
      sym[i]=syms[rnd.Next(0,syms.Length)];
      price[i]=(double)rnd.Next(0,200);
      size[i]=100*rnd.Next(1,10);
    }
    x[0]=time;
    x[1]=sym;
    x[2]=price;
    x[3]=size;
    c.k("insert","mytrade",x);
    c.Close();
  }
}
```


### Simple subscriber

This code subscribes to a ticker plant, and prints updates to the console as they are received.

```c#
using System;
using System.IO;
using System.Net.Sockets;
using kx;

public class Subscriber{
  public static void Main(string[]args){
    c c=null;
    try{
      c=new c("localhost",5001,"username:password");
      c.k("sub[`trade;`MSFT.O`IBM.N]");
      while(true){
        object result=c.k();
        c.Flip flip=c.td(result);
        int nRows=c.n(flip.y[0]);
        int nColumns=c.n(flip.x);
        for(int row=0;row<nRows;row++){
          for(int column=0;column<nColumns;column++)
            System.Console.Write((column>0?",":"")+c.at(flip.y[column],row));
          System.Console.WriteLine();
        }
      }
    }
    finally{
      if(c!=null)c.Close();
    }
  }
}
```

