package nz.work.minecraft.jay;

import java.io.File;
import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.net.URL;
import java.net.URLClassLoader;
import java.util.function.Consumer;

public final class TouchPickAgent {
    public static void premain(String options, Instrumentation instrumentation) {
        try {
            URL probe = TouchPickAgent.class.getProtectionDomain().getCodeSource().getLocation();
            File asm = new File(new File(probe.toURI()).getParentFile(), "jay-touch-asm.jar");
            // Mods may supply a different ASM. Only load our transformer in this loader.
            URLClassLoader isolated = new URLClassLoader(new URL[]{probe, asm.toURI().toURL()},
                ClassLoader.getSystemClassLoader().getParent());
            Consumer<Boolean> ready = entity -> {
                if (entity) TouchPick.vectorHook = true;
                else TouchPick.attackHook = true;
            };
            ClassFileTransformer transformer = (ClassFileTransformer)isolated
                .loadClass("nz.work.minecraft.jay.PickTransformer")
                .getConstructor(Consumer.class).newInstance(ready);
            instrumentation.addTransformer(transformer);
            instrumentation.addTransformer((ClassFileTransformer) isolated
                .loadClass("nz.work.minecraft.jay.FramePacingTransformer").getConstructor().newInstance());
        } catch (Exception | LinkageError error) {
            System.err.println("Jay touch targeting unavailable: " + error);
        }
    }
}
