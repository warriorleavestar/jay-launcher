package nz.work.minecraft.jay;

import java.lang.reflect.*;
import java.util.concurrent.Executor;

public final class TouchPick {
    static volatile boolean vectorHook, attackHook;
    private static volatile TouchPick hold;
    private static final ThreadLocal<Object> ray = new ThreadLocal<>();
    private static Bindings api;
    private final float x, y;

    private TouchPick(float x, float y) { this.x = x; this.y = y; }

    public static Object direction(Object vanilla) {
        Object override = ray.get();
        return override == null ? vanilla : override;
    }

    public static Object heldHit(Object vanilla, Object game) {
        TouchPick finger = hold;
        if (finger == null) return vanilla;
        try { return finger.pick(game); }
        catch (ReflectiveOperationException e) { return null; }
    }

    // All mutable game objects and the temporary vanilla pick fields stay on the client thread.
    private Object pick(Object game) throws ReflectiveOperationException {
        if (api == null) api = new Bindings(game.getClass());
        Object renderer = api.renderer.get(game);
        Object cam = api.camera.invoke(renderer);
        Object plane = api.fov == null ? api.plane.invoke(cam) :
            api.plane.invoke(cam, api.fov.invoke(cam));
        Object vec = api.point.invoke(plane, x * 2f - 1f, 1f - y * 2f);
        Object oldHit = api.hit.get(game), oldEntity = api.entity.get(game);
        ray.set(api.normalize.invoke(vec));
        try {
            api.pick.invoke(api.clientPick ? game : renderer, 1f);
            return api.hit.get(game);
        } finally {
            ray.remove();
            api.hit.set(game, oldHit);
            api.entity.set(game, oldEntity);
        }
    }

    static boolean dispatch(float x, float y, int action) {
        if (action == 103) { hold = null; return true; }
        if (!vectorHook || !attackHook) return false;
        TouchPick finger = new TouchPick(x, y);
        if (action == 102) { hold = finger; return true; }
        try {
            Object game = AndroidGameBootstrap.touchClient();
            if (!(game instanceof Executor)) return false;
            ((Executor)game).execute(() -> {
                try {
                    if (AndroidGameBootstrap.screen(game) != null) return;
                    Object target = finger.pick(game);
                    if (target == null) return;
                    Object previous = api.hit.get(game);
                    api.hit.set(game, target);
                    try {
                        if (((Enum<?>)api.kind.invoke(target)).ordinal() == 1) api.use.invoke(game);
                        else if (((Enum<?>)api.kind.invoke(target)).ordinal() == 2) api.attack.invoke(game);
                    } finally { api.hit.set(game, previous); }
                } catch (ReflectiveOperationException error) { System.err.println("Jay touch pick: " + error); }
            });
            return true;
        } catch (ReflectiveOperationException error) { return false; }
    }

    private static final class Bindings {
        final Field renderer, hit, entity;
        final Method pick, camera, fov, plane, point, normalize, use, attack, kind;
        final boolean clientPick;
        Bindings(Class<?> client) throws ReflectiveOperationException {
            boolean old = client.getName().equals("enn");
            boolean v1219 = client.getName().equals("fzz");
            boolean later = v1219 || client.getName().equals("gfj");
            boolean intermediary = client.getName().equals("net.minecraft.class_310");
            renderer = client.getField(intermediary ? "field_1773" : old ? "j" : later ? "i" : "gameRenderer");
            hit = client.getField(intermediary ? "field_1765" : old ? "w" : later ? "u" : "hitResult");
            entity = client.getField(intermediary ? "field_1692" : old ? "v" : later ? "t" : "crosshairPickEntity");
            Class<?> gr = renderer.getType();
            Method picker;
            try { picker = client.getDeclaredMethod("pick", float.class); }
            catch (NoSuchMethodException e) { picker = gr.getDeclaredMethod(intermediary ? "method_3190" : old || later ? "a" : "pick", float.class); }
            pick = picker;
            pick.setAccessible(true);
            clientPick = picker.getDeclaringClass() == client;
            Method getCamera;
            try { getCamera = gr.getMethod(intermediary ? "method_19418" : old ? "m" : v1219 ? "o" : later ? "p" : "mainCamera"); }
            catch (NoSuchMethodException e) { getCamera = gr.getMethod("getMainCamera"); }
            camera = getCamera;
            Class<?> cam = camera.getReturnType();
            Method projection, angle = null;
            try { projection = cam.getMethod("getNearPlane", float.class); angle = cam.getMethod("getFov"); }
            catch (NoSuchMethodException e) { projection = cam.getMethod(intermediary ? "method_36425" : old ? "j" : later ? "l" : "getNearPlane"); }
            plane = projection;
            fov = angle;
            point = plane.getReturnType().getMethod(intermediary ? "method_36427" : old || later ? "a" : "getPointOnPlane", float.class, float.class);
            normalize = point.getReturnType().getMethod(intermediary ? "method_1029" : old || later ? "d" : "normalize");
            kind = hit.getType().getMethod(intermediary ? "method_17783" : old ? "c" : later ? "d" : "getType");
            use = client.getDeclaredMethod(intermediary ? "method_1583" : old ? "bs" : v1219 ? "bt" : later ? "bv" : "startUseItem");
            attack = client.getDeclaredMethod(intermediary ? "method_1536" : old ? "bj" : v1219 ? "bs" : later ? "bu" : "startAttack");
            use.setAccessible(true);
            attack.setAccessible(true);
        }
    }
}
