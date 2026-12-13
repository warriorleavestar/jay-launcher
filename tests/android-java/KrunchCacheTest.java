package nz.work.minecraft.jay.krunch;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;

public final class KrunchCacheTest {
  public static void main(String[] args) throws IOException {
    Path directory = Files.createDirectory(Path.of(args[0], "physics-test"));
    Path file = directory.resolve("original.so");
    byte[] original = {1, 2, 3};
    byte[] corrupt = {1, 0, 3};
    Files.write(file, original);
    String digest = RuntimeFiles.hash(file);
    RuntimeFiles.InputSource source = () -> new ByteArrayInputStream(original);

    RuntimeFiles.installPinned(file, digest, () -> { throw new AssertionError("Unneeded repair"); });
    Files.write(file, corrupt);
    try {
      RuntimeFiles.installPinned(file, digest, () -> new ByteArrayInputStream(new byte[0]));
      throw new AssertionError("Invalid source accepted");
    } catch (IOException expected) {
      if (!Arrays.equals(Files.readAllBytes(file), corrupt)) throw new AssertionError("Partial repair");
    }

    RuntimeFiles.installPinned(file, digest, source);
    if (!Arrays.equals(Files.readAllBytes(file), original)) throw new AssertionError("Wrong contents");
    Files.delete(file);
    RuntimeFiles.installPinned(file, digest, source);
    if (!Arrays.equals(Files.readAllBytes(file), original)) throw new AssertionError("Missing file");
    try (var files = Files.list(directory)) {
      if (files.count() != 1) throw new AssertionError("Leaked repair file");
    }
  }
}
