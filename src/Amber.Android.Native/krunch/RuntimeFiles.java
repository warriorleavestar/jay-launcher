package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.nio.channels.FileChannel;
import java.nio.file.*;
import java.security.*;
import java.util.*;
import java.util.zip.*;

final class RuntimeFiles {
  private static final String MOD =
      "3e32913a84bf7094e2d28903f5ea0d2b4b885d9e25286ed72ecf477a289ae5ca";
  private static final String PHYSICS =
      "f4cf4a8f499014b1e878a93b7a1fda7826f301d74870c102772c2be005cae1e2";
  private static final String JOML =
      "cac9f22f83a7aa33eebda73c16ff5261e3cb4911b6bafcf4c79ea486099d0c9a";
  private static final Map<String, String> LINKS =
      Map.of(
          "ld-linux-aarch64.so.1",
          "loader",
          "libc.so.6",
          "c",
          "libm.so.6",
          "m",
          "libgcc_s.so.1",
          "gcc",
          "libdl.so.2",
          "libdl",
          "libpthread.so.0",
          "libpthread",
          "librt.so.1",
          "librt");

  static String hash(Path file) throws IOException {
    try {
      var digest = MessageDigest.getInstance("SHA-256");
      try (var in = new DigestInputStream(Files.newInputStream(file), digest)) {
        in.transferTo(OutputStream.nullOutputStream());
      }
      return HexFormat.of().formatHex(digest.digest());
    } catch (NoSuchAlgorithmException impossible) {
      throw new AssertionError(impossible);
    }
  }

  static Path mod(Path mods) throws IOException {
    try (var files = Files.newDirectoryStream(mods, "*.jar")) {
      for (var path : files)
        if (Files.isRegularFile(path) && Files.size(path) == 13825774 && hash(path).equals(MOD))
          return path;
    }
    throw new IOException("Unsupported Krunch mod archive");
  }

  private static InputStream asset(ZipFile zip, String name) throws IOException {
    var entry = zip.getEntry(name);
    if (entry == null || entry.isDirectory())
      throw new IOException("Missing runtime component " + name);
    return zip.getInputStream(entry);
  }

  static Path prepare(Path cache, Path libs, Path apk, Path mods, Path joml) throws IOException {
    Path originalMod = mod(mods);
    Files.createDirectories(cache);
    try (var lockFile =
            FileChannel.open(
                cache.resolve("install.lock"),
                StandardOpenOption.CREATE,
                StandardOpenOption.WRITE);
        var lock = lockFile.lock();
        var app = new ZipFile(apk.toFile())) {
      var runtime = app.getEntry("assets/krunch/guest.zip");
      var worker = app.getEntry("assets/krunch/worker.jar");
      if (runtime == null || worker == null)
        throw new IOException("Missing packaged physics runtime");
      // The package manager may move APKs during an update. Only the embedded JRE
      // determines whether the large runtime needs to be unpacked again.
      String generation =
          "runtime-v2-" + Long.toHexString(runtime.getCrc()) + "-" + runtime.getSize();
      Path target = cache.resolve(generation);
      if (Files.isRegularFile(target.resolve("ready"))) {
        installPhysicsFiles(target, originalMod, joml);
        bindLibraries(target, libs);
        installWorker(target, app, worker);
        return target;
      }
      Path temp = Files.createTempDirectory(cache, "prepare-");
      try {
        Path jre = Files.createDirectory(temp.resolve("jre"));
        try (var archive = new ZipInputStream(asset(app, runtime.getName()))) {
          for (ZipEntry e; (e = archive.getNextEntry()) != null; ) {
            Path file = jre.resolve(e.getName()).normalize();
            if (!file.startsWith(jre)) throw new IOException("Invalid runtime path");
            if (e.isDirectory()) Files.createDirectories(file);
            else {
              Files.createDirectories(file.getParent());
              Files.copy(archive, file);
            }
          }
        }
        if (!Files.isRegularFile(jre.resolve("lib/modules"))
            || !Files.isRegularFile(jre.resolve("lib/server/libjvm.so")))
          throw new IOException("Incomplete Java runtime");
        installPhysicsFiles(temp, originalMod, joml);
        bindLibraries(temp, libs);
        installWorker(temp, app, worker);
        Path links = Files.createDirectory(temp.resolve("gnu"));
        for (var link : LINKS.entrySet()) {
          Path source = Path.of("..", "apk-libs", "libguest" + link.getValue() + ".so");
          Files.createSymbolicLink(links.resolve(link.getKey()), source);
        }
        Files.createSymbolicLink(
            Files.createDirectories(jre.resolve("bin")).resolve("java"),
            Path.of("..", "..", "apk-libs", "libguestjava.so"));
        Files.createFile(temp.resolve("ready"));
        Files.move(temp, target, StandardCopyOption.ATOMIC_MOVE);
        return target;
      } finally {
        if (Files.exists(temp))
          try (var tree = Files.walk(temp)) {
            for (var path : tree.sorted(Comparator.reverseOrder()).toList()) Files.delete(path);
          }
      }
    }
  }

  private static void installPhysicsFiles(Path root, Path originalMod, Path joml) throws IOException {
    try (var mod = new ZipFile(originalMod.toFile())) {
      installPinned(root.resolve("original.so"), PHYSICS, () -> asset(mod, "libKrunchJniarm64.so"));
    }
    installPinned(root.resolve("joml.jar"), JOML, () -> Files.newInputStream(joml));
  }

  interface InputSource {
    InputStream open() throws IOException;
  }

  static void installPinned(Path file, String digest, InputSource source) throws IOException {
    if (Files.isRegularFile(file, LinkOption.NOFOLLOW_LINKS) && hash(file).equals(digest)) return;
    Path next = Files.createTempFile(file.getParent(), "repair-", ".tmp");
    try {
      try (var in = source.open()) {
        Files.copy(in, next, StandardCopyOption.REPLACE_EXISTING);
      }
      if (!hash(next).equals(digest)) throw new IOException("Unexpected contents for " + file.getFileName());
      Files.move(next, file, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
    } finally {
      Files.deleteIfExists(next);
    }
  }

  private static void bindLibraries(Path root, Path libs) throws IOException {
    Path current = libs.toRealPath();
    List<String> names = new ArrayList<>(LINKS.values());
    names.add("java");
    for (String name : names) {
      if (!Files.isRegularFile(current.resolve("libguest" + name + ".so")))
        throw new IOException("Missing packaged physics component: " + name);
    }
    Path link = root.resolve("apk-libs");
    if (Files.isSymbolicLink(link) && Files.readSymbolicLink(link).equals(current)) return;
    Path next = root.resolve("apk-libs-" + UUID.randomUUID());
    try {
      Files.createSymbolicLink(next, current);
      Files.move(next, link, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
    } finally {
      Files.deleteIfExists(next);
    }
  }

  private static void installWorker(Path root, ZipFile apk, ZipEntry entry) throws IOException {
    if (entry.getSize() <= 0 || entry.getSize() > 1024 * 1024)
      throw new IOException("Invalid worker size");
    byte[] expected;
    try (var input = apk.getInputStream(entry)) {
      expected = input.readNBytes((int) entry.getSize() + 1);
    }
    if (expected.length != entry.getSize()) throw new IOException("Incomplete worker");
    Path file = root.resolve("worker.jar");
    if (Files.isRegularFile(file)
        && Files.size(file) == expected.length
        && Arrays.equals(expected, Files.readAllBytes(file))) return;
    Path next = Files.createTempFile(root, "worker-", ".tmp");
    try {
      Files.write(next, expected);
      Files.move(next, file, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
    } finally {
      Files.deleteIfExists(next);
    }
  }
}
