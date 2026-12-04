package nz.work.minecraft.jay;

import java.nio.file.Files;
import java.nio.file.Paths;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.Opcodes;

/** Run with the original 1.20.1 RenderSystem class. Also exercise a valid modified copy. */
public final class FrameTransformerCompatibilityTest {
    public static void main(String[] args) throws Exception {
        byte[] original = Files.readAllBytes(Paths.get(args[0]));
        ClassReader reader = new ClassReader(original);
        ClassWriter modified = new ClassWriter(reader, 0);
        reader.accept(new ClassVisitor(Opcodes.ASM9, modified) {
            @Override public void visitEnd() {
                super.visitField(Opcodes.ACC_PRIVATE | Opcodes.ACC_STATIC, "modMarker", "I", null, null).visitEnd();
                super.visitEnd();
            }
        }, 0);
        System.setProperty("jay.minecraft.baseVersion", "1.20.1");
        FramePacingTransformer transformer = new FramePacingTransformer();
        if (transformer.transform(null, reader.getClassName(), null, null, original) == null)
            throw new AssertionError("Vanilla frame pacing was skipped");
        if (transformer.transform(null, reader.getClassName(), null, null, modified.toByteArray()) != null)
            throw new AssertionError("Changed renderer was rewritten");
    }
}
