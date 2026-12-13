package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.lang.invoke.MethodHandle;
import java.util.*;

public final class RegistryBatch {
  // Added only to the bytecode-checked implementation by the launcher agent.
  public interface Source {
    long jay$registryAddress();
    Map<?, ?> jay$solidStates();
    Map<?, ?> jay$liquidStates();
  }

  public static Iterator<?> remaining(Iterable<?> input, Object registry, MethodHandle first,
      MethodHandle second, MethodHandle third) throws Throwable {
    if (!(registry instanceof Source source) || input.getClass() != ArrayList.class
        || !registry.getClass().getName().equals("org.valkyrienskies.physics_api_krunch.voxel.KrunchLod1BlockRegistry"))
      return input.iterator();
    List<?> rows = (List<?>) input;
    if (rows.size() < Wire.MAX_ROWS) return rows.iterator();
    synchronized (Bridge.class) {
      long address = source.jay$registryAddress();
      if (address == 0) return rows.iterator();
      Map<?, ?> solids = source.jay$solidStates(), liquids = source.jay$liquidStates();
      Class<?> triple = first.type().parameterType(0);
      int[] batch = new int[Wire.MAX_ROWS * 3];
      int pos = 0;
      while (pos < rows.size()) {
        int count = 0;
        for (; count < Wire.MAX_ROWS && pos + count < rows.size(); count++) {
          Object row = rows.get(pos + count);
          if (!triple.isInstance(row)) break;
          Object solid = first.invoke(row), liquid = second.invoke(row), id = third.invoke(row);
          if (!(solid instanceof Integer s) || !(liquid instanceof Integer l) || !(id instanceof Integer block)
              || solids.get(s) == null || liquids.get(l) == null) break;
          batch[count * 3] = s;
          batch[count * 3 + 1] = l;
          batch[count * 3 + 2] = block;
        }
        if (count > 0) send(address, batch, count);
        pos += count;
        // The original loop handles any invalid row after this accepted prefix.
        if (count < Wire.MAX_ROWS) break;
      }
      return rows.listIterator(pos);
    }
  }

  private static void send(long address, int[] batch, int count) {
    try {
      DataOutputStream out = Bridge.out;
      out.writeInt(Wire.REGISTER_BLOCK_ROWS);
      out.writeLong(address);
      out.writeInt(count);
      for (int i = 0; i < count * 3; i++) out.writeInt(batch[i]);
      out.flush();
      int accepted = Bridge.in.readInt();
      if (accepted < 0 || accepted > count) throw new IOException("Invalid physics worker acknowledgement");
      if (accepted < count) throw new IllegalArgumentException("Already existing Lod1BlockState found for lod1BlockStateId");
    } catch (IOException failure) {
      throw new UncheckedIOException("Physics call failed: registerLod1BlockState", failure);
    }
  }

  private RegistryBatch() {}
}
