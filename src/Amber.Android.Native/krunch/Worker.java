package nz.work.minecraft.jay.krunch;

import java.io.*;
import java.lang.invoke.MethodType;
import java.lang.reflect.Method;
import java.net.*;
import java.nio.*;
import java.nio.channels.*;
import java.nio.file.*;
import org.joml.Vector3dc;
import org.valkyrienskies.physics_api_krunch.KrunchByteBuffer;
import org.valkyrienskies.physics_api_krunch.voxel.KrunchLod1BlockRegistry;

public final class Worker {
  public static void main(String[] args) throws Exception {
    System.load(args[0]);
    Wire.Entry[] entries = Wire.entries();
    Method[] methods = new Method[entries.length];
    for (int i = 0; i < methods.length; i++) {
      Wire.Entry e = entries[i];
      MethodType type =
          MethodType.fromMethodDescriptorString(e.desc, Worker.class.getClassLoader());
      methods[i] = Class.forName(e.owner).getDeclaredMethod(e.name, type.parameterArray());
    }
    try (ServerSocketChannel listener = ServerSocketChannel.open(StandardProtocolFamily.UNIX)) {
      listener.bind(UnixDomainSocketAddress.of(args[1]));
      try (SocketChannel client = listener.accept();
          DataInputStream in =
              new DataInputStream(new BufferedInputStream(Channels.newInputStream(client)));
          DataOutputStream out =
              new DataOutputStream(new BufferedOutputStream(Channels.newOutputStream(client)))) {
        Files.deleteIfExists(Path.of(args[1]));
        out.writeInt(Wire.MAGIC);
        out.flush();
        ByteBuffer buffer = null;
        for (; ; ) {
          int id;
          try {
            id = in.readInt();
          } catch (EOFException done) {
            return;
          }
          if (id == Wire.REGISTER_BLOCK_ROWS) {
            Wire.acceptBlockRows(in, out, KrunchLod1BlockRegistry::registerLod1BlockState);
            continue;
          }
          if (id <= 0 || id >= methods.length) throw new IOException("Unknown physics method");
          Wire.Entry e = entries[id];
          Method target = methods[id];
          Class<?>[] types = target.getParameterTypes();
          Object[] values = new Object[types.length];
          for (int i = 0; i < types.length; i++) values[i] = Wire.read(in, types[i]);
          int length = 0;
          if (e.buffer >= 0) {
            length = Wire.size((int) values[e.buffer + 1], 1);
            if (buffer == null || buffer.capacity() < length)
              buffer = ByteBuffer.allocateDirect(length);
            buffer.clear();
            buffer.limit(length);
            if (!e.name.startsWith("get")) {
              int used = Wire.size(in.readInt(), 1);
              if (used > length) throw new IOException("Oversize physics record");
              buffer.put(Wire.readBytes(in, used));
              values[e.buffer + 1] = used;
            }
            values[e.buffer] = KrunchByteBuffer.getDirectBufferAddress(buffer);
          }
          Object result = target.invoke(null, values);
          if (result instanceof Vector3dc v) result = new double[] {v.x(), v.y(), v.z()};
          Wire.write(out, result, Wire.type(e).returnType());
          for (int i = 0; i < types.length; i++)
            if (types[i].isArray()) Wire.write(out, values[i], types[i]);
          if (e.buffer >= 0 && e.name.startsWith("get")) {
            byte[] bytes = new byte[length];
            buffer.position(0);
            buffer.get(bytes);
            out.write(bytes);
          }
          out.flush();
        }
      }
    }
  }
}
