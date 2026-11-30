package jay.skin;

import java.io.File;
import java.lang.reflect.Field;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.*;
import java.util.concurrent.*;
import java.util.function.Supplier;

/** The 26.x vanilla client adapter. Only changes PlayerInfo's cosmetic lookup on the render thread. */
public final class RoomSkinAgent {
    private final Path directory;
    private final Map<Object, Applied> applied = new IdentityHashMap<>();
    private final ClassLoader loader;

    private RoomSkinAgent(Path directory, ClassLoader loader) { this.directory = directory; this.loader = loader; }

    public static void premain(String folder) {
        if (folder == null || folder.isEmpty()) return;
        Thread worker = new Thread(() -> {
            try {
                ClassLoader loader = ClassLoader.getSystemClassLoader();
                Class<?> mc = Class.forName("net.minecraft.client.Minecraft", false, loader);
                RoomSkinAgent adapter = new RoomSkinAgent(new File(folder).toPath(), loader);
                // Don't initialize Minecraft from this thread before the normal game bootstrap.
                while (Thread.getAllStackTraces().keySet().stream().noneMatch(t -> "Render thread".equals(t.getName()))) Thread.sleep(1000);
                while (true) {
                    Object game = mc.getMethod("getInstance").invoke(null);
                    if (game instanceof Executor) {
                        FutureTask<Void> step = new FutureTask<>(() -> { adapter.refresh(game); return null; });
                        ((Executor)game).execute(step);
                        step.get();
                    }
                    Thread.sleep(1000);
                }
            } catch (Exception | LinkageError e) {
                Throwable cause = e;
                while (cause.getCause() != null && cause != cause.getCause()) cause = cause.getCause();
                System.err.println("Jay room skins unavailable: " + cause);
            }
        }, "Jay room skin refresh");
        worker.setDaemon(true);
        worker.start();
    }

    private Class<?> type(String name) throws ClassNotFoundException { return Class.forName(name, false, loader); }

    private static final class Applied {
        final Field lookup;
        final Object previous, replacement, texture, manager;
        final long stamp;
        Applied(Field f, Object old, Object next, Object id, Object manager, long stamp) {
            this.lookup=f; previous=old; replacement=next; texture=id; this.manager=manager; this.stamp=stamp;
        }
        void release(Object info) throws Exception {
            if (lookup.get(info) == replacement) lookup.set(info, previous);
            manager.getClass().getMethod("release", texture.getClass()).invoke(manager, texture);
        }
    }

    private void refresh(Object game) throws Exception {
        if (applied.isEmpty() && !Files.isDirectory(directory) && !Files.isDirectory(directory.resolveSibling("own"))) return;
        Object connection = game.getClass().getMethod("getConnection").invoke(game);
        Collection<?> players = connection == null ? Collections.emptyList()
            : (Collection<?>)connection.getClass().getMethod("getOnlinePlayers").invoke(connection);
        for (Iterator<Map.Entry<Object, Applied>> it = applied.entrySet().iterator(); it.hasNext();) {
            Map.Entry<Object, Applied> entry = it.next();
            if (!players.contains(entry.getKey())) { entry.getValue().release(entry.getKey()); it.remove(); }
        }
        for (Object info : players) {
            Object profile = info.getClass().getMethod("getProfile").invoke(info);
            UUID uuid = (UUID)profile.getClass().getMethod("id").invoke(profile);
            File file = directory.resolve(uuid + ".rgba").toFile();
            if (!file.isFile()) file = directory.resolveSibling("own").resolve(uuid + ".rgba").toFile();
            long stamp = file.length() == 64*64*4 ? file.lastModified() : 0;
            Applied old = applied.get(info);
            if (old != null && old.stamp == stamp) continue;
            if (old != null) { old.release(info); applied.remove(info); }
            if (stamp != 0) {
                byte[] rgba;
                try { rgba = Files.readAllBytes(file.toPath()); } catch (java.io.IOException e) { continue; }
                if (rgba.length == 64*64*4) applied.put(info, apply(game, info, rgba, uuid, stamp));
            }
        }
    }

    private Applied apply(Object game, Object info, byte[] rgba, UUID uuid, long stamp) throws Exception {
        Field lookup = info.getClass().getDeclaredField("skinLookup");
        lookup.setAccessible(true);
        // Vanilla initializes this supplier on the first call to getSkin().
        Object base = info.getClass().getMethod("getSkin").invoke(info);
        Object original = lookup.get(info);
        Class<?> idType = type("net.minecraft.resources.Identifier");
        Object id = idType.getMethod("fromNamespaceAndPath", String.class, String.class).invoke(null, "jay", "room/" + uuid);
        Class<?> imageType = type("com.mojang.blaze3d.platform.NativeImage");
        Object image = imageType.getConstructor(int.class,int.class,boolean.class).newInstance(64,64,false);
        java.lang.reflect.Method pixel = imageType.getMethod("setPixel",int.class,int.class,int.class);
        for (int i = 0; i < rgba.length; i += 4) {
            int color = (rgba[i+3]&255)<<24 | (rgba[i]&255)<<16 | (rgba[i+1]&255)<<8 | (rgba[i+2]&255);
            pixel.invoke(image, (i/4)%64, (i/4)/64, color);
        }
        Object texture = type("net.minecraft.client.renderer.texture.DynamicTexture").getConstructor(Supplier.class,imageType)
            .newInstance((Supplier<String>)() -> "Jay room skin",image);
        Object manager = game.getClass().getMethod("getTextureManager").invoke(game);
        Class<?> asset = type("net.minecraft.core.ClientAsset$Texture");
        Object body = type("net.minecraft.core.ClientAsset$ResourceTexture").getConstructor(idType,idType).newInstance(id,id);
        Class<?> skin = base.getClass();
        Object custom = skin.getConstructor(asset,asset,asset,type("net.minecraft.world.entity.player.PlayerModelType"),boolean.class)
            .newInstance(body,skin.getMethod("cape").invoke(base),skin.getMethod("elytra").invoke(base),skin.getMethod("model").invoke(base),false);
        manager.getClass().getMethod("register",idType,type("net.minecraft.client.renderer.texture.AbstractTexture")).invoke(manager,id,texture);
        Supplier<Object> replacement = () -> custom;
        lookup.set(info, replacement);
        return new Applied(lookup,original,replacement,id,manager,stamp);
    }
}
