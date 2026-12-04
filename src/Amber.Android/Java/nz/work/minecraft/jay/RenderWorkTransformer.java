package nz.work.minecraft.jay;

import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.math.BigInteger;
import org.objectweb.asm.*;
import static org.objectweb.asm.Opcodes.*;

/** The names and instruction shapes below belong to Mojang's vanilla 1.20.1 client. */
final class RenderWorkTransformer {
    private static final String HOOK = "nz/work/minecraft/jay/RenderWork";
    private static final String BUFFER = "Leie$b;";
    private static String fingerprint(String name) {
        switch (name) {
            case "com/mojang/blaze3d/systems/RenderSystem": return "50a798ca81eac9ee56a63d0231a99878ac4e487d07ba5abbe607cc1e5cc50981";
            case "eow": return "b69a46f325f81a47ef2cc983dd6e0427f73e26ebd918db59cc67bcb348d4252c";
            case "eim": return "adab707706a714f9fe52afbaff9ffff586eabd8a25763dc30deb8b6b029b9ada";
            case "eox": return "4b90963da0e7be601b203d3536aadceb2dbe101eab7c167e51ccc8bbe3e85941";
            case "fmp": return "f9820f8e4599febea56bf3aed989d77e8490df624d40f8d71a0e800827069e67";
            case "fjv": return "54cf72c389e8bf00afd1b161b8db08f5e83a4722938c37053757b18a6c2b3510";
            case "fki": return "17a7d62592067116d6f306242036df4023d0083898f1c36c816dea5ebb8f7f97";
            default: return null;
        }
    }

    static boolean matchesVanilla(String name, byte[] bytes) {
        if (name == null) return false;
        String expected = fingerprint(name);
        if (expected == null) return false;
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(bytes);
            return new BigInteger(expected, 16).equals(new BigInteger(1, digest));
        } catch (NoSuchAlgorithmException unavailable) { return false; }
    }

    static byte[] transform(String name, byte[] bytes) {
        if (!matchesVanilla(name, bytes)) return null;
        boolean vanillaTerrain = name.equals("fjv")
            && "1.20.1".equals(System.getProperty("jay.minecraft.version"));
        ClassReader reader = new ClassReader(bytes);
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM9, writer) {
            @Override public MethodVisitor visitMethod(int access, String method, String desc, String sig, String[] errors) {
                MethodVisitor mv = super.visitMethod(access, method, desc, sig, errors);
                boolean health = name.equals("eow") && method.equals("a") && desc.equals("(Leox;F)V");
                boolean quad = name.equals("eox") && method.equals("a") && desc.equals("(Lacq;IIIIIFFFF)V");
                boolean compile = name.equals("fjv") && method.equals("c") && desc.equals("(Lemz;)V");
                boolean drain = name.equals("fmp") && method.equals("f") && desc.equals("()V");
                boolean shader = name.equals("fki") && method.equals("g") && desc.equals("()V");
                boolean draw = name.equals("fjv") && desc.equals("(Lfkf;Leij;DDDLorg/joml/Matrix4f;)V")
                    || name.equals("eim") && desc.equals("(Lorg/joml/Matrix4f;Lorg/joml/Matrix4f;Lfki;)V");
                if (!(health || quad || compile || drain || shader || draw)) return mv;
                return new MethodVisitor(ASM9, mv) {
                    @Override public void visitCode() {
                        super.visitCode();
                        if (vanillaTerrain && draw && method.equals("a")) {
                            super.visitVarInsn(ALOAD, 0);
                            super.visitVarInsn(ALOAD, 1);
                            super.visitMethodInsn(INVOKESTATIC, name, "jay$hasLayer", "(Lfjv;Lfkf;)Z", false);
                            Label present = new Label();
                            super.visitJumpInsn(IFNE, present);
                            super.visitInsn(RETURN);
                            super.visitLabel(present);
                            super.visitFrame(F_SAME, 0, null, 0, null);
                        }
                    }

                    @Override public void visitInvokeDynamicInsn(String target, String type, Handle bootstrap, Object... args) {
                        if (draw && type.equals("(I)Ljava/lang/String;") && args.length == 1
                                && "Sampler\u0001".equals(args[0])
                                && bootstrap.getOwner().equals("java/lang/invoke/StringConcatFactory")) {
                            super.visitMethodInsn(INVOKESTATIC, HOOK, "samplerName", type, false);
                        } else super.visitInvokeDynamicInsn(target,type,bootstrap,args);
                    }
                    @Override public void visitMethodInsn(int op, String owner, String target, String type, boolean itf) {
                        if (vanillaTerrain && draw && method.equals("a") && op == INVOKEVIRTUAL
                                && owner.equals("it/unimi/dsi/fastutil/objects/ObjectArrayList")
                                && target.equals("listIterator")
                                && type.equals("(I)Lit/unimi/dsi/fastutil/objects/ObjectListIterator;")) {
                            // The forward pass starts at the first mesh found above. The
                            // back-to-front translucent pass retains its original start.
                            super.visitVarInsn(ALOAD, 0);
                            super.visitFieldInsn(GETFIELD, name, "jay$firstVisibleMesh", "I");
                            super.visitInsn(IADD);
                            super.visitMethodInsn(op, owner, target, type, itf);
                        } else if (health && owner.equals("eow") && target.equals("e") && type.equals("(Leox;)V"))
                            super.visitMethodInsn(INVOKESTATIC, name, "jay$health", "(Leow;Leox;)V", false);
                        else if (compile && owner.equals("fmp") && target.equals("f") && type.equals("()V"))
                            super.visitMethodInsn(INVOKESTATIC, name, "jay$uploads", "(Lfmp;)V", false);
                        else if (compile && owner.equals("hx") && target.equals("a") && type.equals("(Lgu;)Lhx;")) {
                            // The vanilla loop constructs SectionPos for every visible section.
                            // The light-engine query below is its sole consumer, after isDirty().
                            super.visitInsn(POP);
                            super.visitInsn(ACONST_NULL);
                        } else if (compile && owner.equals("dwt") && target.equals("a") && type.equals("(Lhx;)Z")) {
                            super.visitInsn(POP);
                            super.visitVarInsn(ALOAD, 8); // current RenderChunk
                            super.visitMethodInsn(INVOKEVIRTUAL, "fmp$c", "f", "()Lgu;", false);
                            super.visitMethodInsn(INVOKESTATIC, "hx", "a", "(Lgu;)Lhx;", false);
                            super.visitMethodInsn(op, owner, target, type, itf);
                        } else if (drain && owner.equals("java/util/Queue") && target.equals("poll"))
                            super.visitMethodInsn(INVOKESTATIC, HOOK, "pollUpload", "(Ljava/util/Queue;)Ljava/lang/Object;", false);
                        else if (quad && owner.equals("eie") && target.equals("a") && type.equals("(Leio$b;Leio;)V"))
                            super.visitMethodInsn(INVOKESTATIC, name, "jay$begin", "(Leie;Leio$b;Leio;)V", false);
                        else if (quad && owner.equals("eie") && target.equals("d") && type.equals("()"+BUFFER))
                            super.visitMethodInsn(INVOKESTATIC, name, "jay$end", "(Leie;)V", false);
                        else if (quad && owner.equals("eif") && target.equals("a") && type.equals("("+BUFFER+")V")) {
                            // jay$end submits immediate quads itself.
                        } else if (shader && owner.equals("eia") && target.equals("a") && type.equals("(ILjava/lang/CharSequence;)I")) {
                            // ShaderInstance.updateLocations already resolved this exact sampler at program link.
                            super.visitInsn(POP2);
                            super.visitVarInsn(ALOAD, 0);
                            super.visitFieldInsn(GETFIELD, name, "A", "Ljava/util/List;");
                            super.visitVarInsn(ILOAD, 2);
                            super.visitMethodInsn(INVOKEINTERFACE,"java/util/List","get","(I)Ljava/lang/Object;",true);
                            super.visitTypeInsn(CHECKCAST, "java/lang/Integer");
                            super.visitMethodInsn(INVOKEVIRTUAL,"java/lang/Integer","intValue","()I",false);
                        } else super.visitMethodInsn(op, owner, target, type, itf);
                    }
                };
            }

            @Override public void visitEnd() {
                if (name.equals("eox")) {
                    MethodVisitor begin = helper(this, "jay$begin", "(Leie;Leio$b;Leio;)V");
                    Label done = whenFalse(begin, "beginQuad");
                    for (int i = 0; i < 3; i++) begin.visitVarInsn(ALOAD,i);
                    begin.visitMethodInsn(INVOKEVIRTUAL, "eie","a","(Leio$b;Leio;)V",false);
                    returnAt(begin, done);
                    MethodVisitor end = helper(this, "jay$end", "(Leie;)V");
                    done = whenFalse(end, "immediate");
                    end.visitVarInsn(ALOAD,0);
                    submit(end);
                    returnAt(end, done);
                } else if (name.equals("eow")) {
                    MethodVisitor end = helper(this, "jay$finishHealth", "()V");
                    Label done = whenFalse(end, "finishHealth");
                    end.visitMethodInsn(INVOKESTATIC,"eil","a","()Leil;",false);
                    end.visitMethodInsn(INVOKEVIRTUAL,"eil","c","()Leie;",false);
                    submit(end);
                    returnAt(end, done);
                    scope(this, true);
                } else if (name.equals("fjv")) {
                    scope(this, false);
                    if (vanillaTerrain) {
                        super.visitField(ACC_PRIVATE | ACC_SYNTHETIC, "jay$firstVisibleMesh", "I", null, null).visitEnd();
                        addVisibleLayerCheck(this);
                    }
                }
                super.visitEnd();
            }
        }, 0);
        return writer.toByteArray();
    }

    private static MethodVisitor helper(ClassVisitor owner, String name, String desc) {
        MethodVisitor mv = owner.visitMethod(ACC_PRIVATE | ACC_STATIC | ACC_SYNTHETIC,name,desc,null,null);
        mv.visitCode();
        return mv;
    }
    private static Label whenFalse(MethodVisitor mv, String predicate) {
        Label done = new Label();
        mv.visitMethodInsn(INVOKESTATIC,HOOK,predicate,"()Z",false);
        mv.visitJumpInsn(IFEQ,done);
        return done;
    }
    // The translucent pass also sorts meshes when the camera moves. For the other
    // vanilla layers, check the same compiled meshes as the draw loop before setting
    // up the shader. A rebuilt section is read anew on every pass.
    private static void addVisibleLayerCheck(ClassVisitor owner) {
        String list = "it/unimi/dsi/fastutil/objects/ObjectArrayList";
        MethodVisitor mv = helper(owner, "jay$hasLayer", "(Lfjv;Lfkf;)Z");
        Label scan = new Label();
        Label next = new Label();
        Label empty = new Label();
        Label present = new Label();

        mv.visitVarInsn(ALOAD, 1);
        mv.visitMethodInsn(INVOKESTATIC, "fkf", "f", "()Lfkf;", false);
        mv.visitJumpInsn(IF_ACMPNE, scan);
        mv.visitVarInsn(ALOAD, 0);
        mv.visitInsn(ICONST_0);
        mv.visitFieldInsn(PUTFIELD, "fjv", "jay$firstVisibleMesh", "I");
        mv.visitInsn(ICONST_1);
        mv.visitInsn(IRETURN);

        mv.visitLabel(scan);
        mv.visitFrame(F_SAME, 0, null, 0, null);
        mv.visitVarInsn(ALOAD, 0);
        mv.visitFieldInsn(GETFIELD, "fjv", "A", "L" + list + ";");
        mv.visitVarInsn(ASTORE, 2);
        mv.visitInsn(ICONST_0);
        mv.visitVarInsn(ISTORE, 3);

        mv.visitLabel(next);
        mv.visitFrame(F_APPEND, 2, new Object[]{list, INTEGER}, 0, null);
        mv.visitVarInsn(ILOAD, 3);
        mv.visitVarInsn(ALOAD, 2);
        mv.visitMethodInsn(INVOKEVIRTUAL, list, "size", "()I", false);
        mv.visitJumpInsn(IF_ICMPGE, empty);
        mv.visitVarInsn(ALOAD, 2);
        mv.visitVarInsn(ILOAD, 3);
        mv.visitMethodInsn(INVOKEVIRTUAL, list, "get", "(I)Ljava/lang/Object;", false);
        mv.visitTypeInsn(CHECKCAST, "fjv$a");
        mv.visitFieldInsn(GETFIELD, "fjv$a", "a", "Lfmp$c;");
        mv.visitMethodInsn(INVOKEVIRTUAL, "fmp$c", "d", "()Lfmp$b;", false);
        mv.visitVarInsn(ALOAD, 1);
        mv.visitMethodInsn(INVOKEVIRTUAL, "fmp$b", "a", "(Lfkf;)Z", false);
        mv.visitJumpInsn(IFEQ, present);
        mv.visitIincInsn(3, 1);
        mv.visitJumpInsn(GOTO, next);

        mv.visitLabel(empty);
        mv.visitFrame(F_SAME, 0, null, 0, null);
        mv.visitInsn(ICONST_0);
        mv.visitInsn(IRETURN);
        mv.visitLabel(present);
        mv.visitFrame(F_SAME, 0, null, 0, null);
        mv.visitVarInsn(ALOAD, 0);
        mv.visitVarInsn(ILOAD, 3);
        mv.visitFieldInsn(PUTFIELD, "fjv", "jay$firstVisibleMesh", "I");
        mv.visitInsn(ICONST_1);
        mv.visitInsn(IRETURN);
        mv.visitMaxs(0, 0);
        mv.visitEnd();
    }

    private static void submit(MethodVisitor mv) {
        mv.visitMethodInsn(INVOKEVIRTUAL,"eie","d","()"+BUFFER,false);
        mv.visitMethodInsn(INVOKESTATIC,"eif","a","("+BUFFER+")V",false);
    }
    private static void returnAt(MethodVisitor mv, Label label) {
        mv.visitLabel(label);
        mv.visitFrame(F_SAME,0,null,0,null);
        mv.visitInsn(RETURN);
        mv.visitMaxs(0,0);
        mv.visitEnd();
    }
    // try/finally limits batching to the vanilla health/armor/food pass, and
    // limits upload budgeting to a normal frame (full drains elsewhere still work).
    private static void scope(ClassVisitor owner, boolean health) {
        MethodVisitor mv = helper(owner,health?"jay$health":"jay$uploads",health?"(Leow;Leox;)V":"(Lfmp;)V");
        Label start = new Label(), end = new Label(), handler = new Label();
        mv.visitTryCatchBlock(start,end,handler,null);
        mv.visitMethodInsn(INVOKESTATIC,HOOK,health?"beginHealth":"beginUploads","()V",false);
        mv.visitLabel(start);
        mv.visitVarInsn(ALOAD,0);
        if (health) mv.visitVarInsn(ALOAD,1);
        mv.visitMethodInsn(INVOKEVIRTUAL,health?"eow":"fmp",health?"e":"f",health?"(Leox;)V":"()V",false);
        mv.visitLabel(end);
        String finishOwner = health?"eow":HOOK, finish = health?"jay$finishHealth":"finishUploads";
        mv.visitMethodInsn(INVOKESTATIC,finishOwner,finish,"()V",false);
        mv.visitInsn(RETURN);
        mv.visitLabel(handler);
        mv.visitFrame(F_SAME1,0,null,1,new Object[]{"java/lang/Throwable"});
        mv.visitMethodInsn(INVOKESTATIC,finishOwner,finish,"()V",false);
        mv.visitInsn(ATHROW);
        mv.visitMaxs(0,0);
        mv.visitEnd();
    }
}
