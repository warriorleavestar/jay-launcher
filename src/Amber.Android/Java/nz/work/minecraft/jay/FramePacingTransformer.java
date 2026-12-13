package nz.work.minecraft.jay;

import java.lang.instrument.ClassFileTransformer;
import java.security.ProtectionDomain;
import org.objectweb.asm.*;

public final class FramePacingTransformer implements ClassFileTransformer {
    private static final String RENDER_SYSTEM = "com/mojang/blaze3d/systems/RenderSystem";

    @Override public byte[] transform(ClassLoader loader, String name, Class<?> type,
                                      ProtectionDomain domain, byte[] bytes) {
        if (!"1.20.1".equals(System.getProperty("jay.minecraft.baseVersion")))
            return null;
        if ("dan200/computercraft/client/render/RenderTypes".equals(name) && Boolean.getBoolean("jay.cc.skipUnusedMonitorShader"))
            return skipUnusedMonitorShader(bytes);
        if (WorldEditTransformer.BLOCK_STATE.equals(name)) return WorldEditTransformer.transform(bytes);
        if (KrunchRegistrationTransformer.isTarget(name) && System.getProperty("jay.krunch.apk") != null)
            return KrunchRegistrationTransformer.transform(name, bytes);
        if (!RENDER_SYSTEM.equals(name)) return RenderWorkTransformer.transform(name, bytes);
        if (!RenderWorkTransformer.matchesVanilla(name, bytes)) return null;
        ClassReader reader = new ClassReader(bytes);
        // Vanilla drops the FPS parameter from the stack map after its first use.
        // Recompute this method's frames because the clock update now uses it again.
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_FRAMES);
        boolean[] changed = { false };
        reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
            @Override public MethodVisitor visitMethod(int flags, String method, String desc,
                                                       String signature, String[] exceptions) {
                MethodVisitor mv = super.visitMethod(flags, method, desc, signature, exceptions);
                if (!"limitDisplayFPS".equals(method) || !"(I)V".equals(desc) || (flags & Opcodes.ACC_STATIC) == 0)
                    return mv;
                return new MethodVisitor(api, mv) {
                    private boolean readClock, waited;
                    @Override public void visitMethodInsn(int op, String owner, String target, String signature, boolean itf) {
                        if (op == Opcodes.INVOKESTATIC && "org/lwjgl/glfw/GLFW".equals(owner)
                                && "glfwWaitEventsTimeout".equals(target) && "(D)V".equals(signature))
                            waited = true;
                        super.visitMethodInsn(op, owner, target, signature, itf);
                    }
                    @Override public void visitFieldInsn(int op, String owner, String field, String signature) {
                        if (RENDER_SYSTEM.equals(owner) && "lastDrawTime".equals(field) && "D".equals(signature)) {
                            if (op == Opcodes.GETSTATIC) readClock = true;
                            if (op == Opcodes.PUTSTATIC && readClock && waited) {
                                super.visitFieldInsn(Opcodes.GETSTATIC, owner, field, signature);
                                super.visitVarInsn(Opcodes.ILOAD, 0);
                                super.visitMethodInsn(Opcodes.INVOKESTATIC, "nz/work/minecraft/jay/FramePacing",
                                    "afterWait", "(DDI)D", false);
                                changed[0] = true;
                            }
                        }
                        super.visitFieldInsn(op, owner, field, signature);
                    }
                };
            }
        }, 0);
        return changed[0] ? writer.toByteArray() : null;
    }

    private static byte[] skipUnusedMonitorShader(byte[] bytes) {
        // CC:Tweaked 1.115's BEST selects its VBO renderer. Its unconditional TBO
        // shader registration still requires samplerBuffer, absent from GLES 3.0.
        ClassReader reader = new ClassReader(bytes);
        ClassWriter writer = new ClassWriter(reader, 0);
        String monitor = "dan200/computercraft/shared/peripheral/monitor/MonitorRenderer";
        String config = "dan200/computercraft/shared/config/Config";
        boolean[] matched = { false };
        reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
            @Override public MethodVisitor visitMethod(int flags, String method, String desc,
                    String signature, String[] exceptions) {
                MethodVisitor mv = super.visitMethod(flags, method, desc, signature, exceptions);
                if (!"registerShaders".equals(method) || (flags & Opcodes.ACC_STATIC) == 0 ||
                        !"(Lnet/minecraft/server/packs/resources/ResourceProvider;Ljava/util/function/BiConsumer;)V".equals(desc))
                    return mv;
                return new MethodVisitor(api, mv) {
                    @Override public void visitCode() {
                        super.visitCode();
                        Label register = new Label();
                        super.visitFieldInsn(Opcodes.GETSTATIC, config, "monitorRenderer", "L" + monitor + ";");
                        super.visitFieldInsn(Opcodes.GETSTATIC, monitor, "TBO", "L" + monitor + ";");
                        super.visitJumpInsn(Opcodes.IF_ACMPEQ, register);
                        super.visitInsn(Opcodes.RETURN);
                        super.visitLabel(register);
                        super.visitFrame(Opcodes.F_SAME, 0, null, 0, null);
                    }
                    @Override public void visitLdcInsn(Object value) {
                        if ("computercraft/monitor_tbo".equals(value)) matched[0] = true;
                        super.visitLdcInsn(value);
                    }
                };
            }
        }, 0);
        return matched[0] ? writer.toByteArray() : null;
    }
}
