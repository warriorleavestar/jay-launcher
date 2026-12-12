package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.lang.invoke.MethodType;
import java.lang.ref.WeakReference;
import java.net.*;
import java.nio.*;
import java.nio.channels.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.TimeUnit;

public final class Bridge {
  static final Wire.Entry[] entries = Wire.entries();
  static final Map<Long, WeakReference<ByteBuffer>> buffers = new HashMap<>();
  static DataInputStream in;
  static DataOutputStream out;

  interface Child {
    boolean isAlive();

    void destroyForcibly();
  }

  static Child worker;

  private static native void startChild(String[] arguments, String logPath) throws IOException;

  private static native boolean childAlive();

  private static native void stopChild();

  public static synchronized void start() throws Exception {
    if (worker != null) throw new IllegalStateException("Physics worker already started");
    Path home = Path.of(System.getProperty("user.home"));
    Path cache = home.resolve("kr");
    Path libs =
        Arrays.stream(System.getProperty("java.library.path").split(File.pathSeparator))
            .map(Path::of)
            .filter(p -> Files.isRegularFile(p.resolve("libguestloader.so")))
            .findFirst()
            .orElseThrow();
    Path base =
        RuntimeFiles.prepare(
            cache,
            libs,
            Path.of(System.getProperty("jay.krunch.apk")),
            Path.of(System.getProperty("user.dir"), "mods"),
            home.resolve("minecraft/libraries/org/joml/joml/1.10.5/joml-1.10.5.jar"));
    Path jre = base.resolve("jre"), links = base.resolve("gnu");
    Path dir = Files.createTempDirectory(cache, "k");
    Path socket = dir.resolve("s");
    String search = links + ":" + jre.resolve("lib") + ":" + jre.resolve("lib/server");
    String[] arguments = {
      "--library-path",
      search,
      jre.resolve("bin/java").toString(),
      "-Xms8m",
      "-Xmx96m",
      "-Djava.home=" + jre,
      "-cp",
      base.resolve("worker.jar") + ":" + base.resolve("joml.jar"),
      "nz.work.minecraft.jay.krunch.Worker",
      base.resolve("original.so").toString(),
      socket.toString()
    };
    startChild(arguments, dir.resolve("worker.log").toString());
    worker =
        new Child() {
          public boolean isAlive() {
            return childAlive();
          }

          public void destroyForcibly() {
            stopChild();
          }
        };
    connect(socket, dir);
  }

  static void connect(Path socket, Path dir) throws Exception {
    connect(socket, dir, TimeUnit.SECONDS.toNanos(30));
  }

  static void connect(Path socket, Path dir, long timeoutNanos) throws Exception {
    long start = System.nanoTime();
    SocketChannel channel = null;
    try {
      while (channel == null) {
        startupTimeLeft(start, timeoutNanos, dir);
        if (Files.exists(socket)) {
          SocketChannel candidate = SocketChannel.open(StandardProtocolFamily.UNIX);
          try {
            // Local AF_UNIX connect may briefly see a bound socket before listen().
            candidate.configureBlocking(false);
            boolean connected = candidate.connect(UnixDomainSocketAddress.of(socket));
            while (!connected) {
              startupTimeLeft(start, timeoutNanos, dir);
              connected = candidate.finishConnect();
              if (!connected) Thread.sleep(5);
            }
            channel = candidate;
          } catch (ConnectException retry) {
            candidate.close();
          } catch (Exception failure) {
            candidate.close();
            throw failure;
          }
        }
        if (channel == null) Thread.sleep(10);
      }
      ByteBuffer hello = ByteBuffer.allocate(Integer.BYTES);
      try (Selector selector = Selector.open()) {
        channel.register(selector, SelectionKey.OP_READ);
        while (hello.hasRemaining()) {
          long remaining = startupTimeLeft(start, timeoutNanos, dir);
          if (channel.read(hello) < 0)
            throw new EOFException("Physics worker closed before handshake");
          if (hello.hasRemaining()) {
            selector.select(Math.max(1, TimeUnit.NANOSECONDS.toMillis(remaining)));
            selector.selectedKeys().clear();
          }
        }
      }
      if (hello.flip().getInt() != Wire.MAGIC)
        throw new IOException("Invalid physics worker handshake");
      channel.configureBlocking(true);
      in = new DataInputStream(new BufferedInputStream(Channels.newInputStream(channel)));
      out = new DataOutputStream(new BufferedOutputStream(Channels.newOutputStream(channel)));
    } catch (Exception failure) {
      if (channel != null) channel.close();
      worker.destroyForcibly();
      worker = null;
      throw failure;
    }
  }

  private static long startupTimeLeft(long start, long timeoutNanos, Path dir) throws IOException {
    long remaining = timeoutNanos - (System.nanoTime() - start);
    if (remaining <= 0 || !worker.isAlive())
      throw new IOException("Physics worker startup failed: " + dir.resolve("worker.log"));
    return remaining;
  }

  public static synchronized void remember(long address, ByteBuffer buffer) {
    if (address == 0 || !buffer.isDirect())
      throw new IllegalArgumentException("Missing direct buffer");
    buffers.entrySet().removeIf(e -> e.getValue().get() == null);
    buffers.put(address, new WeakReference<>(buffer));
  }

  public static synchronized Object call(int id, Object[] values) {
    Wire.Entry e = entries[id];
    MethodType type = Wire.type(e);
    try {
      ByteBuffer buffer = null;
      if (e.buffer >= 0) {
        WeakReference<ByteBuffer> ref = buffers.get((Long) values[e.buffer]);
        ByteBuffer src = ref == null ? null : ref.get();
        if (src == null) throw new IOException("Unregistered Krunch buffer");
        int len = Wire.size((Integer) values[e.buffer + 1], 1);
        if (len > src.capacity()) throw new IOException("Oversize Krunch buffer");
        // Upstream writes the registration and chunk records with relative puts from offset 0.
        int used = e.name.startsWith("get") ? len : src.position();
        if (used > len) throw new IOException("Invalid serialized physics record");
        buffer = src.duplicate().clear().limit(used);
        values[e.buffer] = 0L;
      }
      out.writeInt(id);
      for (int i = 0; i < values.length; i++) Wire.write(out, values[i], type.parameterType(i));
      if (buffer != null && !e.name.startsWith("get")) {
        byte[] bytes = new byte[buffer.remaining()];
        buffer.get(bytes);
        out.writeInt(bytes.length);
        out.write(bytes);
      }
      out.flush();
      Object result = Wire.read(in, type.returnType());
      for (int i = 0; i < values.length; i++) {
        Class<?> t = type.parameterType(i);
        if (!t.isArray()) continue;
        Object updated = Wire.read(in, t);
        int length = java.lang.reflect.Array.getLength(values[i]);
        if (java.lang.reflect.Array.getLength(updated) != length)
          throw new IOException("Invalid array size");
        System.arraycopy(updated, 0, values[i], 0, length);
      }
      if (buffer != null && e.name.startsWith("get"))
        buffer.put(Wire.readBytes(in, buffer.remaining()));
      return result;
    } catch (IOException failure) {
      throw new UncheckedIOException("Physics call failed: " + e.name, failure);
    }
  }
}
