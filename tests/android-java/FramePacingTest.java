package nz.work.minecraft.jay;

public final class FramePacingTest {
    public static void main(String[] args) {
        for (int fps : new int[] {30, 60, 120, 144}) {
            double step = 1.0 / fps;
            double scheduled = 10.0;
            for (int frame = 0; frame < 120; frame++) {
                double previous = scheduled;
                double actual = previous + step + .0004;
                scheduled = FramePacing.afterWait(actual, previous, fps);
                if (Math.abs(scheduled - (10 + (frame + 1) * step)) > .0000001)
                    throw new AssertionError("Timer oversleep accumulated across frames");
            }
            double stalled = scheduled + 3 * step;
            if (FramePacing.afterWait(stalled, scheduled, fps) != stalled ||
                    FramePacing.afterWait(2, scheduled, fps) != 2 ||
                    FramePacing.afterWait(2, -Double.MAX_VALUE, fps) != 2)
                throw new AssertionError("Stall, clock reset or first frame carried an old deadline");
        }
        if (FramePacing.afterWait(2, 1.99, 0) != 2)
            throw new AssertionError("Invalid cap should keep the original timestamp");
    }
}
