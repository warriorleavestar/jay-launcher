package nz.work.minecraft.jay;

import java.util.Queue;

/** Hooks called only by the vanilla 1.20.1 render thread. */
public final class RenderWork {
    private RenderWork() {}
    private static boolean inHealth, pendingHealth;
    private static final String[] SAMPLERS = {
        "Sampler0", "Sampler1", "Sampler2", "Sampler3", "Sampler4", "Sampler5",
        "Sampler6", "Sampler7", "Sampler8", "Sampler9", "Sampler10", "Sampler11"
    };
    public static String samplerName(int unit) {
        return unit >= 0 && unit < SAMPLERS.length ? SAMPLERS[unit] : "Sampler" + unit;
    }
    private static long uploadStart;
    private static int frameUploads;

    public static void beginHealth() { inHealth = true; }
    public static boolean beginQuad() {
        if (!inHealth) return true;
        if (pendingHealth) return false;
        pendingHealth = true;
        return true;
    }
    public static boolean immediate() { return !inHealth; }
    public static boolean finishHealth() {
        boolean pending = pendingHealth;
        inHealth = pendingHealth = false;
        return pending;
    }

    public static void beginUploads() {
        uploadStart = System.nanoTime();
        frameUploads = 0;
    }
    public static void finishUploads() { uploadStart = 0; }
    public static Object pollUpload(Queue<?> queue) {
        // Always advance the FIFO. A single upload cannot be interrupted.
        if (uploadStart != 0) {
            if (frameUploads > 0 && (frameUploads >= 4 || System.nanoTime() - uploadStart >= 750_000L))
                return null;
            frameUploads++;
        }
        return queue.poll();
    }
}
