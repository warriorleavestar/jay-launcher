package nz.work.minecraft.jay;

import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Base64;
import org.objectweb.asm.*;
import static org.objectweb.asm.Opcodes.*;

final class WorldEditTransformer {
    static final String BLOCK_STATE = "com/sk89q/worldedit/world/block/BlockState";
    private static final String IMMUTABLE = "com/google/common/collect/ImmutableMap";
    private static final String INDEX = "nz/work/minecraft/jay/WorldEditStateIndex";
    // Forge may rewrite constant pool indexes and debug tables during loading.
    private static String digest(ClassReader reader) throws NoSuchAlgorithmException {
        ClassWriter selected = new ClassWriter(0);
        selected.visit(V1_8, ACC_PUBLIC, BLOCK_STATE, null, "java/lang/Object", null);
        reader.accept(new ClassVisitor(ASM9) {
            @Override public MethodVisitor visitMethod(int access, String name, String desc, String sig, String[] ex) {
                return name.equals("generateStateMap") || name.equals("populate") ?
                    selected.visitMethod(access, name, desc, null, null) : null;
            }
        }, ClassReader.SKIP_FRAMES | ClassReader.SKIP_DEBUG);
        selected.visitEnd();
        return Base64.getEncoder().encodeToString(MessageDigest.getInstance("SHA-256").digest(selected.toByteArray()));
    }
    static byte[] transform(byte[] bytes) {
        ClassReader reader = new ClassReader(bytes);
        try {
            if (!"TOCvBjJoLYH8WfJXGiic8THjy0KDCPrpoIk3vbfQzO0=".equals(digest(reader))) return null;
        } catch (NoSuchAlgorithmException unavailable) {
            return null;
        }
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM9, writer) {
            @Override public MethodVisitor visitMethod(int access, String name, String desc, String sig, String[] ex) {
                MethodVisitor dest = super.visitMethod(access, name, desc, sig, ex);
                if (!name.equals("generateStateMap")) return dest;
                return new MethodVisitor(ASM9, dest) {
                    boolean indexLocal;
                    @Override public void visitFrame(int type, int n, Object[] local, int stack, Object[] items) {
                        if (indexLocal && n > 1) {
                            local = local.clone();
                            local[1] = "java/util/Map";
                        }
                        super.visitFrame(type, n, local, stack, items);
                    }
                    @Override public void visitMethodInsn(int op, String owner, String method, String signature, boolean itf) {
                        if (op == INVOKEVIRTUAL && owner.equals(IMMUTABLE) && method.equals("values")) {
                            // The builder in slot 1 has already produced the immutable state map.
                            super.visitInsn(DUP);
                            super.visitMethodInsn(INVOKESTATIC, INDEX, "forPopulation", "(Ljava/util/Map;)Ljava/util/Map;", false);
                            super.visitVarInsn(ASTORE, 1);
                            indexLocal = true;
                        }
                        if (op == INVOKESPECIAL && owner.equals(BLOCK_STATE) && method.equals("populate")) {
                            super.visitInsn(POP);
                            super.visitVarInsn(ALOAD, 1);
                        }
                        super.visitMethodInsn(op, owner, method, signature, itf);
                    }
                };
            }
        }, ClassReader.EXPAND_FRAMES);
        return writer.toByteArray();
    }
}
