package nz.work.minecraft.jay;

/** Keeps small Android timer overruns from shifting every subsequent frame deadline. */
public final class FramePacing {
    private FramePacing() {}

    public static double afterWait(double now, double previous, int fps) {
        if (fps <= 0) return now;
        double period = 1.0 / fps;
        double deadline = previous + period;
        double late = now - deadline;
        // A slow draw, resume or clock reset starts a new schedule. Never let a
        // fast follow-up consume more than half a frame of recovery time.
        return late >= 0 && late < period / 2 ? deadline : now;
    }
}
