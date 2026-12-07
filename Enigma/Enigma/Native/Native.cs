using System.Net;
using System.Runtime.InteropServices;

namespace Enigma.Native;

internal static unsafe class Errno
{
    public const int EINTR = 4, ENOMEM = 12, EACCES = 13, EAGAIN = 11, EMFILE = 24, ENFILE = 23,
        EPIPE = 32, EADDRINUSE = 98, EADDRNOTAVAIL = 99, ECONNABORTED = 103, ENOBUFS = 105;

    /// <summary>errno straight after a SuppressGCTransition call.</summary>
    public static int Current => Marshal.GetLastSystemError();

    /// <summary>errno after a call declared with SetLastError = true.</summary>
    public static int LastPInvoke => Marshal.GetLastPInvokeError();

    public static string Describe(int errno) => errno switch
    {
        EADDRINUSE => "EADDRINUSE: that port is already in use (find the owner with: ss -ltnp | grep <port>)",
        EACCES => "EACCES: permission denied (ports below 1024 need root or CAP_NET_BIND_SERVICE)",
        EADDRNOTAVAIL => "EADDRNOTAVAIL: that address does not belong to this machine",
        EMFILE => "EMFILE: this process ran out of file descriptors (raise it with: ulimit -n)",
        ENFILE => "ENFILE: the system ran out of file descriptors",
        _ => $"errno {errno}",
    };
}

internal static unsafe class Libc
{
    [DllImport("libc", SetLastError = true)] public static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] public static extern int bind(int fd, void* addr, uint len);
    [DllImport("libc", SetLastError = true)] public static extern int listen(int fd, int backlog);
    [DllImport("libc", SetLastError = true)] public static extern int getsockname(int fd, void* addr, uint* len);
    [DllImport("libc", SetLastError = true)] public static extern int setsockopt(int fd, int level, int name, void* value, uint len);
    [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
    [DllImport("libc")] public static extern int shutdown(int fd, int how);
    [DllImport("libc", SetLastError = true)] public static extern int epoll_create1(int flags);
    [DllImport("libc", SetLastError = true)] public static extern int eventfd(uint initval, int flags);
    [DllImport("libc", SetLastError = true)] public static extern nint read(int fd, void* buf, nuint count);
    [DllImport("libc", SetLastError = true)] public static extern nint write(int fd, void* buf, nuint count);
    [DllImport("libc", SetLastError = true)] public static extern int epoll_wait(int epfd, void* events, int maxevents, int timeout);
    [DllImport("libc", SetLastError = true)] public static extern int sched_getaffinity(int pid, nuint size, byte* mask);
    [DllImport("libc", SetLastError = true)] public static extern int sched_setaffinity(int pid, nuint size, byte* mask);

    // Non-blocking calls: no GC transition, they never wait.
    [DllImport("libc"), SuppressGCTransition] public static extern int epoll_ctl(int epfd, int op, int fd, void* ev);
    [DllImport("libc", EntryPoint = "epoll_wait"), SuppressGCTransition] public static extern int epoll_poll(int epfd, void* events, int maxevents, int timeout);
    [DllImport("libc"), SuppressGCTransition] public static extern nint recv(int fd, void* buf, nuint len, int flags);
    [DllImport("libc"), SuppressGCTransition] public static extern nint send(int fd, void* buf, nuint len, int flags);
    [DllImport("libc"), SuppressGCTransition] public static extern int accept4(int fd, void* addr, uint* len, int flags);
}

internal static unsafe class Epoll
{
    public const uint EPOLLIN = 0x001, EPOLLOUT = 0x004, EPOLLERR = 0x008, EPOLLHUP = 0x010, EPOLLRDHUP = 0x2000;
    public const uint EPOLLET = 1u << 31;

    private const int EPOLL_CLOEXEC = 0x80000, EPOLL_CTL_ADD = 1, EFD_NONBLOCK = 0x800, EFD_CLOEXEC = 0x80000;

    // epoll_event is packed on x86-64 (12 bytes) and naturally aligned elsewhere (16 bytes).
    public static readonly int EventSize = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 12 : 16;
    private static readonly int DataOffset = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 4 : 8;

    public static (int Epfd, int WakeFd) CreateWithWake(ulong wakeToken)
    {
        int epfd = Libc.epoll_create1(EPOLL_CLOEXEC);
        if (epfd < 0)
        {
            throw new InvalidOperationException($"epoll_create1 failed: {Errno.Describe(Errno.LastPInvoke)}");
        }

        int wakeFd = Libc.eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
        if (wakeFd < 0 || Add(epfd, wakeFd, EPOLLIN, wakeToken) != 0)
        {
            Libc.close(epfd);
            throw new InvalidOperationException("could not set up the reactor's eventfd");
        }

        return (epfd, wakeFd);
    }

    public static int Add(int epfd, int fd, uint events, ulong data)
    {
        byte* ev = stackalloc byte[16];
        *(uint*)ev = events;
        System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ev + DataOffset, data);
        return Libc.epoll_ctl(epfd, EPOLL_CTL_ADD, fd, ev);
    }

    public static uint Mask(byte* events, int i) => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(events + (i * EventSize));

    public static ulong Data(byte* events, int i) => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(events + (i * EventSize) + DataOffset);
}

internal static unsafe class Cpus
{
    public static int[] Allowed()
    {
        byte* mask = stackalloc byte[128];
        new Span<byte>(mask, 128).Clear();
        if (Libc.sched_getaffinity(0, 128, mask) != 0)
        {
            return [];
        }

        var list = new List<int>();
        for (int i = 0; i < 1024; i++)
        {
            if ((mask[i / 8] & (1 << (i % 8))) != 0)
            {
                list.Add(i);
            }
        }

        return [.. list];
    }

    public static void Pin(int cpu)
    {
        byte* mask = stackalloc byte[128];
        new Span<byte>(mask, 128).Clear();
        mask[cpu / 8] |= (byte)(1 << (cpu % 8));
        Libc.sched_setaffinity(0, 128, mask);
    }
}

internal static unsafe class Sockets
{
    private const int AF_INET = 2, SOCK_STREAM = 1, SOCK_NONBLOCK = 0x800, SOCK_CLOEXEC = 0x80000;
    private const int SOL_SOCKET = 1, SO_REUSEADDR = 2, SO_REUSEPORT = 15, IPPROTO_TCP = 6, TCP_NODELAY = 1;

    public const int AcceptFlags = SOCK_NONBLOCK | SOCK_CLOEXEC;

    public static int OpenListener(IPAddress address, int port, bool reusePort, int backlog, out int boundPort)
    {
        int fd = Libc.socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
        if (fd < 0)
        {
            throw new InvalidOperationException($"socket() failed: {Errno.Describe(Errno.LastPInvoke)}");
        }

        int one = 1;
        Libc.setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, 4);
        if (reusePort)
        {
            Libc.setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &one, 4);
        }

        // Accepted sockets inherit this on Linux.
        Libc.setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, 4);

        byte* sa = stackalloc byte[16];
        new Span<byte>(sa, 16).Clear();
        sa[0] = AF_INET;
        sa[2] = (byte)(port >> 8);
        sa[3] = (byte)port;
        address.TryWriteBytes(new Span<byte>(sa + 4, 4), out _);

        if (Libc.bind(fd, sa, 16) != 0)
        {
            int errno = Errno.LastPInvoke;
            Libc.close(fd);
            throw new InvalidOperationException($"could not bind {address}:{port}: {Errno.Describe(errno)}");
        }

        if (Libc.listen(fd, backlog) != 0)
        {
            int errno = Errno.LastPInvoke;
            Libc.close(fd);
            throw new InvalidOperationException($"listen() failed: {Errno.Describe(errno)}");
        }

        uint len = 16;
        Libc.getsockname(fd, sa, &len);
        boundPort = (sa[2] << 8) | sa[3];
        return fd;
    }
}
