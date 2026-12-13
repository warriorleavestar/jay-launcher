package nz.work.minecraft.jay;

import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Arrays;
import java.util.Base64;
import org.objectweb.asm.*;
import static org.objectweb.asm.Opcodes.*;

// Only the discarded-return loop and the exact registry implementation shipped
// in VS 2.3.0-beta.10 may use the batched protocol. Other loops keep their JNI calls.
final class KrunchRegistrationTransformer {
    private static final String ENGINE = "org/valkyrienskies/core/impl/shadow/Aq";
    private static final String REGISTRY = "org/valkyrienskies/physics_api_krunch/voxel/KrunchLod1BlockRegistry";
    private static final String REGISTRY_API = "Lorg/valkyrienskies/physics_api/Lod1BlockRegistry;";
    private static final String INT_MAP = "Lit/unimi/dsi/fastutil/ints/Int2ObjectMap;";
    private static final String BATCH = "nz/work/minecraft/jay/krunch/RegistryBatch";
    private static final String REGISTER_LISTS = "(Ljava/util/List;Ljava/util/List;Ljava/util/List;)V";

    static boolean isTarget(String name) {
        return ENGINE.equals(name) || REGISTRY.equals(name);
    }

    // Forge can re-emit class files with different pool indexes or debug tables.
    // Re-encode only the methods whose semantics the fast path depends on.
    static String methodDigest(String name, ClassReader reader) {
        ClassWriter selected = new ClassWriter(0);
        selected.visit(V1_8, ACC_PUBLIC, name, null, "java/lang/Object", null);
        reader.accept(new ClassVisitor(ASM9) {
            @Override public MethodVisitor visitMethod(int access, String method, String desc, String sig, String[] ex) {
                boolean keep = ENGINE.equals(name) ? method.equals("a") && desc.equals(REGISTER_LISTS)
                        : (method.equals("registerLod1BlockState") && desc.startsWith("(III)"))
                                || method.equals("isDeleted") || method.equals("ensureNotDeleted");
                return keep ? selected.visitMethod(access, method, desc, null, null) : null;
            }
        }, ClassReader.SKIP_DEBUG | ClassReader.SKIP_FRAMES);
        selected.visitEnd();
        try {
            return Base64.getEncoder().encodeToString(MessageDigest.getInstance("SHA-256").digest(selected.toByteArray()));
        } catch (NoSuchAlgorithmException unavailable) {
            return "";
        }
    }

    static byte[] transform(String name, byte[] bytes) {
        ClassReader reader = new ClassReader(bytes);
        boolean engine = ENGINE.equals(name);
        String expected = engine ? "CJheGXaFiBZBrVAvu1oa0X3jA9fC8/RX6SMqg+IaQyE=" : "5s8Npti9Hgf2q32Jn1aRh03WxykFK+OBd5xl9vJuMyw=";
        if (!expected.equals(methodDigest(name, reader))) return null;
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        if (!engine) {
            reader.accept(new ClassVisitor(ASM9, writer) {
                @Override public void visit(int version, int access, String owner, String signature, String parent, String[] interfaces) {
                    String[] implemented = Arrays.copyOf(interfaces, interfaces.length + 1);
                    implemented[interfaces.length] = BATCH + "$Source";
                    super.visit(version, access, owner, signature, parent, implemented);
                }
                @Override public void visitEnd() {
                    getter("jay$registryAddress", "J", "blockRegistryAddress", "J", LRETURN);
                    getter("jay$solidStates", "Ljava/util/Map;", "lod1SolidBlockStateMap", INT_MAP, ARETURN);
                    getter("jay$liquidStates", "Ljava/util/Map;", "lod1LiquidBlockStateMap", INT_MAP, ARETURN);
                    super.visitEnd();
                }
                private void getter(String method, String result, String field, String fieldType, int ret) {
                    MethodVisitor m = super.visitMethod(ACC_PUBLIC | ACC_SYNTHETIC, method, "()" + result, null, null);
                    m.visitCode();
                    m.visitVarInsn(ALOAD, 0);
                    m.visitFieldInsn(GETFIELD, REGISTRY, field, fieldType);
                    m.visitInsn(ret);
                    m.visitMaxs(0, 0);
                    m.visitEnd();
                }
            }, 0);
        } else {
            reader.accept(new ClassVisitor(ASM9, writer) {
                @Override public MethodVisitor visitMethod(int access, String method, String desc, String sig, String[] ex) {
                    MethodVisitor mv = super.visitMethod(access, method, desc, sig, ex);
                    if (!method.equals("a") || !desc.equals(REGISTER_LISTS)) return mv;
                    return new MethodVisitor(api, mv) {
                        int iterators;
                        @Override public void visitMethodInsn(int op, String owner, String target, String type, boolean itf) {
                            if (op == INVOKEINTERFACE && owner.equals("java/lang/Iterable") && target.equals("iterator")
                                    && ++iterators == 3) {
                                super.visitVarInsn(ALOAD, 0);
                                super.visitFieldInsn(GETFIELD, ENGINE, "n", REGISTRY_API);
                                for (String get : new String[]{"getFirst", "getSecond", "getThird"})
                                    super.visitLdcInsn(new Handle(H_INVOKEVIRTUAL, "kotlin/Triple", get, "()Ljava/lang/Object;", false));
                                String handle = "Ljava/lang/invoke/MethodHandle;";
                                super.visitMethodInsn(INVOKESTATIC, BATCH, "remaining",
                                        "(Ljava/lang/Iterable;Ljava/lang/Object;" + handle + handle + handle + ")Ljava/util/Iterator;", false);
                            } else super.visitMethodInsn(op, owner, target, type, itf);
                        }
                    };
                }
            }, 0);
        }
        return writer.toByteArray();
    }
}
