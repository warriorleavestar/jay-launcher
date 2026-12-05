package nz.work.minecraft.jay;

import java.lang.instrument.ClassFileTransformer;
import java.security.ProtectionDomain;
import org.objectweb.asm.*;
import java.util.function.Consumer;

// Only the two vanilla input readers and the eye-ray direction are adapted. The game still
// decides reach, entity occlusion, block face, tool speed and whether an action is permitted.
public final class PickTransformer implements ClassFileTransformer {
    private final Consumer<Boolean> ready;
    public PickTransformer(Consumer<Boolean> ready) { this.ready = ready; }

    public byte[] transform(ClassLoader loader, String name, Class<?> type, ProtectionDomain domain, byte[] bytes) {
        if (name == null) return null;
        boolean intermediary = name.equals("net/minecraft/class_1297") || name.equals("net/minecraft/class_310");
        if (intermediary && !"1.20.1".equals(System.getProperty("jay.minecraft.baseVersion"))) return null;
        boolean v1219 = name.equals("fzz") || name.equals("cdv");
        if (v1219) {
            String version = System.getProperty("jay.minecraft.baseVersion");
            if (!"1.21.9".equals(version) && !"1.21.10".equals(version)) return null;
        }
        final boolean entity;
        switch (name) {
            case "net/minecraft/world/entity/Entity": case "net/minecraft/class_1297": case "bfj": case "cgk": case "cdv": entity = true; break;
            case "net/minecraft/client/Minecraft": case "net/minecraft/class_310": case "enn": case "gfj": case "fzz": entity = false; break;
            default: return null;
        }
        ClassReader reader = new ClassReader(bytes);
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        boolean[] changed = {false};
        reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
            @Override public MethodVisitor visitMethod(int flags, String method, String desc, String signature, String[] exceptions) {
                MethodVisitor mv = super.visitMethod(flags, method, desc, signature, exceptions);
                if (entity) {
                    String vector = intermediary ? "net/minecraft/class_243" : name.equals("bfj") ? "eei" : v1219 ? "foh" : name.equals("cgk") ? "ftm" : "net/minecraft/world/phys/Vec3";
                    String view = intermediary ? "method_5828" : name.equals("bfj") ? "f" : (v1219 || name.equals("cgk")) ? "h" : "getViewVector";
                    if (!method.equals(view) || !desc.equals("(F)L" + vector + ";")) return mv;
                    return new MethodVisitor(api, mv) {
                        @Override public void visitInsn(int op) {
                            if (op == Opcodes.ARETURN) {
                                visitMethodInsn(Opcodes.INVOKESTATIC, "nz/work/minecraft/jay/TouchPick",
                                    "direction", "(Ljava/lang/Object;)Ljava/lang/Object;", false);
                                visitTypeInsn(Opcodes.CHECKCAST, vector);
                                changed[0] = true;
                            }
                            super.visitInsn(op);
                        }
                    };
                }
                String start = intermediary ? "method_1536" : name.equals("enn") ? "bj" : v1219 ? "bs" : name.equals("gfj") ? "bu" : "startAttack";
                String hold = intermediary ? "method_1590" : name.equals("enn") ? "g" : v1219 ? "d" : name.equals("gfj") ? "e" : "continueAttack";
                String hit = intermediary ? "field_1765" : name.equals("enn") ? "w" : (v1219 || name.equals("gfj")) ? "u" : "hitResult";
                if (!(method.equals(start) && desc.equals("()Z") || method.equals(hold) && desc.equals("(Z)V"))) return mv;
                return new MethodVisitor(api, mv) {
                    @Override public void visitFieldInsn(int op, String owner, String field, String fieldDesc) {
                        super.visitFieldInsn(op, owner, field, fieldDesc);
                        if (op == Opcodes.GETFIELD && owner.equals(name) && field.equals(hit)) {
                            visitVarInsn(Opcodes.ALOAD, 0);
                            visitMethodInsn(Opcodes.INVOKESTATIC, "nz/work/minecraft/jay/TouchPick",
                                "heldHit", "(Ljava/lang/Object;Ljava/lang/Object;)Ljava/lang/Object;", false);
                            visitTypeInsn(Opcodes.CHECKCAST, Type.getType(fieldDesc).getInternalName());
                            changed[0] = true;
                        }
                    }
                };
            }
        }, 0);
        if (!changed[0]) return null;
        ready.accept(entity);
        return writer.toByteArray();
    }
}
