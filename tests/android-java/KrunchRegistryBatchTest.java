package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.util.*;

public final class KrunchRegistryBatchTest {
  public static void main(String[] args) throws IOException {
    for (int duplicate : new int[] {-1, 0, 31, 63}) {
      var frame = new ByteArrayOutputStream();
      var write = new DataOutputStream(frame);
      write.writeLong(123);
      write.writeInt(Wire.MAX_ROWS);
      for (int i = 0; i < Wire.MAX_ROWS; i++) {
        write.writeInt(i + 1000);
        write.writeInt(i + 5000);
        write.writeInt(i);
      }
      write.writeInt(0x12345678); // Start of the next request on this connection.
      var input = new DataInputStream(new ByteArrayInputStream(frame.toByteArray()));
      var results = new ByteArrayOutputStream();
      List<Integer> attempted = new ArrayList<>();
      Wire.acceptBlockRows(input, new DataOutputStream(results), (registry, id, solid, liquid) -> {
        if (registry != 123 || id != attempted.size() || solid != id + 1000 || liquid != id + 5000)
          throw new AssertionError("Wrong native call");
        attempted.add(id);
        return id != duplicate;
      });
      int expected = duplicate < 0 ? Wire.MAX_ROWS : duplicate;
      if (attempted.size() != (duplicate < 0 ? expected : expected + 1))
        throw new AssertionError("Registered a row after failure");
      var reply = new DataInputStream(new ByteArrayInputStream(results.toByteArray()));
      if (reply.readInt() != expected || reply.read() != -1 || input.readInt() != 0x12345678)
        throw new AssertionError("Wrong accepted prefix or stream position");
    }
    for (int invalid : new int[] {-1, 0, Wire.MAX_ROWS + 1}) {
      var frame = new ByteArrayOutputStream();
      var write = new DataOutputStream(frame);
      write.writeLong(1);
      write.writeInt(invalid);
      try {
        Wire.acceptBlockRows(new DataInputStream(new ByteArrayInputStream(frame.toByteArray())),
            new DataOutputStream(OutputStream.nullOutputStream()), (r,i,s,l) -> { throw new AssertionError(); });
        throw new AssertionError("Accepted invalid row count");
      } catch (IOException expected) {
        if (!expected.getMessage().contains("batch size")) throw expected;
      }
    }
  }
}
