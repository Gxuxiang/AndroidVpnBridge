package local.androidvpnbridge.agent;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

final class HttpProxy implements AutoCloseable {
    static final int PORT = 28180;
    private static final String STATUS_PATH = "/_androidvpnbridge_status";
    private static final String STATS_PATH = "/_androidvpnbridge_stats";
    private static final int MAX_HEADER_BYTES = 32 * 1024;

    interface Upstream {
        boolean available();
        Socket connect(String host, int port) throws IOException;
        default long memoryKiB() { return 0; }
    }

    private final Upstream upstream;
    private final ServerSocket listener = new ServerSocket();
    private final ExecutorService workers = Executors.newCachedThreadPool();
    private final Set<Socket> active = ConcurrentHashMap.newKeySet();
    private final Semaphore slots = new Semaphore(64);
    private final String session = UUID.randomUUID().toString();
    private final AtomicLong upload = new AtomicLong();
    private final AtomicLong download = new AtomicLong();
    private final AtomicInteger connections = new AtomicInteger();

    HttpProxy(Upstream upstream) throws IOException {
        this.upstream = upstream;
    }

    void start() throws IOException {
        listener.bind(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), PORT));
        workers.execute(this::accept);
    }

    void closeConnections() {
        for (Socket socket : active) closeQuietly(socket);
    }

    @Override public void close() {
        try { listener.close(); } catch (IOException ignored) {}
        closeConnections();
        workers.shutdownNow();
    }

    private void accept() {
        while (!listener.isClosed()) {
            try {
                Socket client = listener.accept();
                if (!slots.tryAcquire()) {
                    closeQuietly(client);
                    continue;
                }
                active.add(client);
                try {
                    workers.execute(() -> serve(client));
                } catch (RejectedExecutionException stopped) {
                    active.remove(client);
                    closeQuietly(client);
                    slots.release();
                }
            } catch (IOException stopped) {
                return;
            }
        }
    }

    private void serve(Socket client) {
        try (Socket owned = client) {
            client.setSoTimeout(15_000);
            InputStream input = new BufferedInputStream(client.getInputStream());
            OutputStream output = client.getOutputStream();
            Request request;
            URI uri;
            boolean tunnel;
            try {
                request = readRequest(input);
                if ("GET".equals(request.method) && STATUS_PATH.equals(request.target)) {
                    reply(output, "200 OK", upstream.available() ? "AndroidVpnBridge:ready" : "AndroidVpnBridge:waiting");
                    return;
                }
                if ("GET".equals(request.method) && STATS_PATH.equals(request.target)) {
                    String body = "{\"session\":\"" + session + "\",\"upload\":" + upload.get()
                        + ",\"download\":" + download.get() + ",\"connections\":" + connections.get()
                        + ",\"memoryKiB\":" + Math.max(0, upstream.memoryKiB()) + "}";
                    reply(output, "200 OK", "application/json", body);
                    return;
                }
                tunnel = "CONNECT".equals(request.method);
                uri = URI.create(tunnel ? "http://" + request.target : request.target);
                if (!"http".equalsIgnoreCase(uri.getScheme()) || uri.getHost() == null
                    || uri.getRawUserInfo() != null || uri.getRawFragment() != null
                    || uri.getPort() == 0 || uri.getPort() > 65535
                    || (tunnel && (uri.getPort() < 1 || !uri.getRawPath().isEmpty() || uri.getRawQuery() != null))) {
                    throw new IllegalArgumentException("Invalid target");
                }
            } catch (IllegalArgumentException invalid) {
                reply(output, "400 Bad Request", "Invalid HTTP proxy request");
                return;
            }

            Socket remote;
            try {
                remote = upstream.connect(uri.getHost(), uri.getPort() < 0 ? 80 : uri.getPort());
            } catch (IOException unreachable) {
                reply(output, "502 Bad Gateway", "The Android VPN could not reach this destination");
                return;
            }

            active.add(remote);
            connections.incrementAndGet();
            try (Socket target = remote) {
                if (tunnel) {
                    client.setSoTimeout(0);
                    write(output, "HTTP/1.1 200 Connection Established\r\n\r\n");
                    workers.execute(() -> relay(input, remote, upload));
                    relay(remote.getInputStream(), client, download);
                } else {
                    forwardHttp(request, uri, input, output, remote);
                }
            } finally {
                connections.decrementAndGet();
                active.remove(remote);
            }
        } catch (IOException | RejectedExecutionException disconnected) {
            // Normal when a browser or the VPN closes either side of a tunnel.
        } finally {
            active.remove(client);
            slots.release();
        }
    }

    private void forwardHttp(Request request, URI uri, InputStream input,
                                    OutputStream output, Socket remote) throws IOException {
        Set<String> ignored = new HashSet<>(Arrays.asList(
            "host", "connection", "proxy-connection", "proxy-authorization", "keep-alive",
            "te", "trailer", "transfer-encoding", "upgrade", "content-length", "expect"));
        long length = 0;
        boolean hasLength = false;
        for (Header header : request.headers) {
            if ("connection".equals(header.name)) {
                for (String token : header.value.split(",")) ignored.add(token.trim().toLowerCase(Locale.ROOT));
            }
            if ("transfer-encoding".equals(header.name)) {
                reply(output, "501 Not Implemented", "Use HTTPS for streaming HTTP request bodies");
                return;
            }
            if ("expect".equals(header.name)) {
                reply(output, "417 Expectation Failed", "HTTP Expect is unavailable on the bridge");
                return;
            }
            if ("content-length".equals(header.name)) {
                if (hasLength || !header.value.matches("[0-9]{1,18}")) {
                    reply(output, "400 Bad Request", "Invalid Content-Length");
                    return;
                }
                length = Long.parseLong(header.value);
                hasLength = true;
            }
        }

        OutputStream destination = counted(remote.getOutputStream(), upload);
        String path = uri.getRawPath().isEmpty() ? "/" : uri.getRawPath();
        if (uri.getRawQuery() != null) path += "?" + uri.getRawQuery();
        write(destination, request.method + " " + path + " HTTP/1.1\r\nHost: "
            + uri.getRawAuthority() + "\r\nConnection: close\r\n");
        for (Header header : request.headers) {
            if (!ignored.contains(header.name)) write(destination, header.name + ": " + header.value + "\r\n");
        }
        if (hasLength) write(destination, "Content-Length: " + length + "\r\n");
        write(destination, "\r\n");
        copy(input, destination, length);
        remote.setSoTimeout(60_000);
        copy(remote.getInputStream(), counted(output, download), Long.MAX_VALUE);
    }

    private static Request readRequest(InputStream input) throws IOException {
        String first = readLine(input, MAX_HEADER_BYTES);
        String[] parts = first.split(" ", -1);
        if (parts.length != 3 || !token(parts[0]) || parts[1].isEmpty()
            || !("HTTP/1.1".equals(parts[2]) || "HTTP/1.0".equals(parts[2]))) {
            throw new IllegalArgumentException("Invalid request line");
        }
        List<Header> headers = new ArrayList<>();
        int budget = MAX_HEADER_BYTES - first.length() - 2;
        while (true) {
            String line = readLine(input, budget);
            if (line.isEmpty()) break;
            budget -= line.length() + 2;
            int colon = line.indexOf(':');
            if (colon < 1 || !token(line.substring(0, colon))) throw new IllegalArgumentException("Invalid header");
            headers.add(new Header(line.substring(0, colon).toLowerCase(Locale.ROOT), line.substring(colon + 1).trim()));
        }
        return new Request(parts[0], parts[1], headers);
    }

    private static boolean token(String value) {
        return value.matches("[!#$%&'*+.^_|~0-9A-Za-z-]+");
    }

    private static String readLine(InputStream input, int budget) throws IOException {
        ByteArrayOutputStream line = new ByteArrayOutputStream();
        while (line.size() + 2 <= budget) {
            int next = input.read();
            if (next < 0) throw new IOException("Client closed");
            if (next == '\r' && input.read() == '\n') return line.toString("ISO-8859-1");
            if ((next < 0x20 && next != '\t') || next == 0x7f) throw new IllegalArgumentException("Invalid line");
            line.write(next);
        }
        throw new IllegalArgumentException("Request header too large");
    }

    private static void relay(InputStream source, Socket destination, AtomicLong bytes) {
        try {
            copy(source, counted(destination.getOutputStream(), bytes), Long.MAX_VALUE);
            destination.shutdownOutput();
        } catch (IOException closed) {
            closeQuietly(destination);
        }
    }

    private static OutputStream counted(OutputStream destination, AtomicLong bytes) {
        return new FilterOutputStream(destination) {
            @Override public void write(int value) throws IOException {
                out.write(value);
                bytes.incrementAndGet();
            }

            @Override public void write(byte[] buffer, int offset, int count) throws IOException {
                out.write(buffer, offset, count);
                bytes.addAndGet(count);
            }
        };
    }

    private static void copy(InputStream source, OutputStream destination, long remaining) throws IOException {
        byte[] buffer = new byte[16 * 1024];
        while (remaining > 0) {
            int count = source.read(buffer, 0, (int) Math.min(remaining, buffer.length));
            if (count < 0) break;
            destination.write(buffer, 0, count);
            remaining -= count;
        }
    }

    private static void write(OutputStream output, String text) throws IOException {
        output.write(text.getBytes(StandardCharsets.ISO_8859_1));
    }

    private static void reply(OutputStream output, String status, String body) throws IOException {
        reply(output, status, "text/plain", body);
    }

    private static void reply(OutputStream output, String status, String contentType, String body) throws IOException {
        write(output, "HTTP/1.1 " + status + "\r\nContent-Type: " + contentType + "\r\nConnection: close\r\nContent-Length: "
            + body.length() + "\r\n\r\n" + body);
    }

    private static void closeQuietly(Socket socket) {
        try { socket.close(); } catch (IOException ignored) {}
    }

    private static final class Request {
        final String method;
        final String target;
        final List<Header> headers;
        Request(String method, String target, List<Header> headers) {
            this.method = method;
            this.target = target;
            this.headers = headers;
        }
    }

    private static final class Header {
        final String name;
        final String value;
        Header(String name, String value) { this.name = name; this.value = value; }
    }
}
