package nz.work.minecraft.jay;

import java.util.ArrayDeque;
import java.util.Queue;

public final class RenderWorkTest {
    public static void main(String[] args) throws InterruptedException {
        if (!RenderWork.immediate() || !RenderWork.beginQuad())
            throw new AssertionError("normal HUD quad must submit immediately");
        RenderWork.beginHealth();
        if (RenderWork.finishHealth())
            throw new AssertionError("empty health pass tried to end an unopened buffer");
        RenderWork.beginHealth();
        if (!RenderWork.beginQuad() || RenderWork.beginQuad() || RenderWork.immediate())
            throw new AssertionError("consecutive status sprites must share the first buffer");
        if (!RenderWork.finishHealth() || !RenderWork.immediate() || RenderWork.finishHealth())
            throw new AssertionError("batch must submit once and restore immediate drawing");

        for (int unit = -1; unit <= 12; unit++)
            if (!("Sampler" + unit).equals(RenderWork.samplerName(unit)))
                throw new AssertionError("incorrect shader sampler name for unit " + unit);

        Queue<String> uploads = new ArrayDeque<>();
        uploads.add("first");
        uploads.add("second");
        RenderWork.beginUploads();
        Thread.sleep(10);
        if (!"first".equals(RenderWork.pollUpload(uploads)) || RenderWork.pollUpload(uploads) != null)
            throw new AssertionError("an over-budget frame must make progress and keep pending work");
        RenderWork.finishUploads();
        if (!"second".equals(RenderWork.pollUpload(uploads)) || !uploads.isEmpty())
            throw new AssertionError("full drains must see the remaining queued upload");

        for (int i = 0; i < 8; i++) uploads.add(Integer.toString(i));
        RenderWork.beginUploads();
        int drained = 0;
        while (RenderWork.pollUpload(uploads) != null) drained++;
        RenderWork.finishUploads();
        if (drained < 1 || drained > 4 || uploads.size() != 8 - drained)
            throw new AssertionError("frame upload cap lost work or failed to bound a burst");
        for (int i = drained; i < 8; i++)
            if (!Integer.toString(i).equals(RenderWork.pollUpload(uploads)))
                throw new AssertionError("queued uploads must remain ordered");
    }
}
