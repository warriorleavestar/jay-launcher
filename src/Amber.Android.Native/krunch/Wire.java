package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.lang.invoke.MethodType;
import java.nio.charset.StandardCharsets;
import java.util.*;

final class Wire {
  static final int MAGIC = 0x4b524e31, MAX = 64 * 1024 * 1024;

  static final int REGISTER_BLOCK_ROWS = -1, MAX_ROWS = 64;

  interface BlockRegistrar {
    boolean register(long registry, int id, int solid, int liquid);
  }

  static void acceptBlockRows(DataInputStream in, DataOutputStream out, BlockRegistrar registrar) throws IOException {
    long registry = in.readLong();
    int count = in.readInt();
    if (count < 1 || count > Wire.MAX_ROWS) throw new IOException("Invalid block registry batch size");
    int accepted = 0;
    for (int i = 0; i < count; i++) {
      int solid = in.readInt(), liquid = in.readInt(), id = in.readInt();
      // Drain the complete frame even if the native registry rejected an earlier row.
      if (accepted == i && registrar.register(registry, id, solid, liquid))
        accepted++;
    }
    out.writeInt(accepted);
    out.flush();
  }

  static final class Entry {
    final String owner, name, desc;
    final int buffer;
    final MethodType type;

    Entry(String line) {
      String[] f = line.split("\t");
      owner = f[0];
      name = f[1];
      desc = f[2];
      buffer = Integer.parseInt(f[3]);
      type =
          MethodType.fromMethodDescriptorString(
              desc.replace("Lorg/joml/Vector3dc;", "[D"), Wire.class.getClassLoader());
    }
  }

  static Entry[] entries() {
    try (BufferedReader r =
        new BufferedReader(
            new InputStreamReader(
                Wire.class.getResourceAsStream("/abi.tsv"), StandardCharsets.UTF_8))) {
      return r.lines().map(Entry::new).toArray(Entry[]::new);
    } catch (IOException e) {
      throw new UncheckedIOException(e);
    }
  }

  static int size(int count, int element) throws IOException {
    if (count < 0 || count > MAX / element)
      throw new IOException("invalid Krunch frame length: " + count);
    return count;
  }

  static void write(DataOutputStream out, Object value, Class<?> type) throws IOException {
    if (type == void.class) return;
    if (type == long.class) out.writeLong((Long) value);
    else if (type == int.class) out.writeInt((Integer) value);
    else if (type == boolean.class) out.writeBoolean((Boolean) value);
    else if (type == double.class) out.writeDouble((Double) value);
    else if (type == String.class) out.writeUTF((String) value);
    else if (type == byte[].class) {
      byte[] a = (byte[]) value;
      out.writeInt(size(a.length, 1));
      out.write(a);
    } else if (type == int[].class) {
      int[] a = (int[]) value;
      out.writeInt(size(a.length, 4));
      for (int v : a) out.writeInt(v);
    } else if (type == double[].class) {
      double[] a = (double[]) value;
      out.writeInt(size(a.length, 8));
      for (double v : a) out.writeDouble(v);
    } else throw new IOException("Unsupported field " + type);
  }

  static Object read(DataInputStream in, Class<?> type) throws IOException {
    if (type == void.class) return null;
    if (type == long.class) return in.readLong();
    if (type == int.class) return in.readInt();
    if (type == boolean.class) return in.readBoolean();
    if (type == double.class) return in.readDouble();
    if (type == String.class) return in.readUTF();
    if (type == byte[].class) {
      byte[] a = new byte[size(in.readInt(), 1)];
      in.readFully(a);
      return a;
    }
    if (type == int[].class) {
      int[] a = new int[size(in.readInt(), 4)];
      for (int i = 0; i < a.length; i++) a[i] = in.readInt();
      return a;
    }
    if (type == double[].class) {
      double[] a = new double[size(in.readInt(), 8)];
      for (int i = 0; i < a.length; i++) a[i] = in.readDouble();
      return a;
    }
    throw new IOException("Unsupported field " + type);
  }

  static byte[] readBytes(DataInputStream in, int len) throws IOException {
    byte[] bytes = new byte[size(len, 1)];
    in.readFully(bytes);
    return bytes;
  }

  static MethodType type(Entry e) {
    return e.type;
  }
}
