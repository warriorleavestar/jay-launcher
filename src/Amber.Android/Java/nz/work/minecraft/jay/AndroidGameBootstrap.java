package nz.work.minecraft.jay;

import java.lang.ref.WeakReference;
import java.lang.reflect.InvocationHandler;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.lang.reflect.Field;
import java.lang.reflect.Constructor;
import java.lang.reflect.Modifier;
import java.lang.reflect.InvocationTargetException;
import java.io.IOException;
import java.io.OutputStream;
import java.io.PrintStream;
import java.io.ByteArrayOutputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.StringJoiner;
import java.io.File;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.concurrent.atomic.AtomicReference;

/** Supplies LWJGL OpenGL entry points through Jay's EGL-backed GLFW bridge before Minecraft starts. */
public final class AndroidGameBootstrap {
    private static Field minecraftInstance;
    private static Method minecraftInstanceMethod;
    private static Field minecraftMouse;
    private static Field minecraftKeyboard;
    private static Field minecraftWindow;
    private static Field minecraftScreen;
    private static Field gameMode, destroyProgress, destroyDelay, isDestroying;
    private static Field destroyBlockPos, levelRenderer, viewArea, sectionMesh;
    private static Method renderSectionAt;
    private static MiningMesh minedMesh;
    private static boolean breakAwaitingMesh;
    private static volatile boolean miningSamplePending;
    private static volatile int lastMiningDamage = -1;
    private static volatile long lastMiningSampleAt;
    private static Method pauseGame;
    private static Field minecraftGui;
    private static Method guiScreen;
    private static Field minecraftHitResult;
    private static Field mouseX;
    private static Field mouseY;
    private static Method windowHandle;
    private static Method windowWidth;
    private static Method windowHeight;
    private static Method windowGuiScale;
    private static Method mouseMove;
    private static boolean mouseMoveHasDeltas;
    private static Method mouseButton;
    private static Constructor<?> mouseInput;
    private static Method mouseInputFactory;
    private static Object mouseInputFactoryOwner;
    private static boolean legacyIntegerMouseButtons;
    private static boolean oneBasedMouseButtons;
    private static Method mouseScroll;
    private static Method minecraftExecute;
    private static Method keyboardKey;
    private static Method keyboardChar;
    private static Constructor<?> keyEvent;
    private static Constructor<?> characterEvent;
    private static Method startAttack;
    private static Method startUseItem;
    private static Class<?> blockHitType;
    private static Class<?> containerScreenType;
    private static Method containerHoveredSlot;
    private static Method containerSlotClicked;
    private static Field screenWidth;
    private static Field screenHeight;
    private static Field screenFocused;
    private static String editBoxName;
    private static String multilineEditBoxName;
    private static String editorHitTestName;
    private static Field slotId;
    private static Method slotGetItem;
    private static Field itemStackCount;
    private static Method itemStackGetCount;
    private static Object pickupClickType;
    private static Object pickupAllClickType;
    private static boolean inputBridgeReady;
    private static boolean inputBridgeFailed;
    private static volatile Thread fabricMainThread;
    private static boolean inputDispatchErrorLogged;
    private static volatile int lastGuiScale;

    private AndroidGameBootstrap() {}

    /** Routes the embedded HotSpot JVM's console through Jay's native Android host. */
    static final class LogcatOutputStream extends OutputStream {
        private static final int MAX_CHUNK = 3500;
        private final int priority;
        private final Sink sink;
        private final ByteArrayOutputStream line = new ByteArrayOutputStream();

        interface Sink {
            void write(int priority, byte[] message);
        }

        LogcatOutputStream(int priority) {
            this(priority, LogcatOutputStream::writeLogcat);
        }

        LogcatOutputStream(int priority, Sink sink) {
            this.priority = priority;
            this.sink = sink;
        }

        private static native void writeLogcat(int priority, byte[] message);

        @Override public synchronized void write(int value) throws IOException {
            int byteValue = value & 0xff;
            if (byteValue == '\n') flushLine(true);
            else if (byteValue != '\r') line.write(byteValue);
        }

        @Override public synchronized void write(byte[] bytes, int offset, int length) throws IOException {
            for (int index = 0; index < length; index++) write(bytes[offset + index]);
        }

        @Override public synchronized void flush() throws IOException {
            flushLine(false);
        }

        private void flushLine(boolean endOfLine) throws IOException {
            if (line.size() == 0) return;
            byte[] buffered = line.toByteArray();
            int completeLength = endOfLine ? buffered.length : completeUtf8PrefixLength(buffered);
            if (completeLength == 0) return;
            String text = new String(buffered, 0, completeLength, StandardCharsets.UTF_8);
            for (int start = 0; start < text.length();) {
                int end = start;
                int encodedLength = 0;
                while (end < text.length()) {
                    int codePoint = text.codePointAt(end);
                    int nextLength = utf8Length(codePoint);
                    if (end > start && encodedLength + nextLength > MAX_CHUNK) break;
                    encodedLength += nextLength;
                    end += Character.charCount(codePoint);
                }
                sink.write(priority, text.substring(start, end).getBytes(StandardCharsets.UTF_8));
                start = end;
            }
            line.reset();
            line.write(buffered, completeLength, buffered.length - completeLength);
        }

        private static int completeUtf8PrefixLength(byte[] bytes) {
            int end = bytes.length;
            int lead = end - 1;
            int continuationBytes = 0;
            while (lead >= 0 && (bytes[lead] & 0xc0) == 0x80 && continuationBytes < 3) {
                lead--;
                continuationBytes++;
            }
            if (lead < 0) return end;
            int first = bytes[lead] & 0xff;
            int expected = first < 0x80 ? 1
                : (first & 0xe0) == 0xc0 ? 2
                : (first & 0xf0) == 0xe0 ? 3
                : (first & 0xf8) == 0xf0 ? 4
                : 1;
            return expected > continuationBytes + 1 ? lead : end;
        }

        private static int utf8Length(int codePoint) {
            if (codePoint <= 0x7f) return 1;
            if (codePoint <= 0x7ff) return 2;
            if (codePoint <= 0xffff) return 3;
            return 4;
        }
    }

    static void routeConsoleToLogcat() {
        try {
            System.setOut(new PrintStream(new LogcatOutputStream(4), true, "UTF-8"));
            System.setErr(new PrintStream(new LogcatOutputStream(6), true, "UTF-8"));
        } catch (IOException unavailable) {
            System.err.println("Jay could not attach the embedded console to logcat: " + unavailable);
        }
    }

    private static synchronized boolean prepareInputBridge() {
        if (inputBridgeReady) return true;
        if (inputBridgeFailed) return false;
        try {
            String bridgeKind;
            boolean version1211 = "1.21.1".equals(System.getProperty("jay.minecraft.baseVersion"));
            if (fabricMainThread != null) {
                ClassLoader loader = fabricMainThread.getContextClassLoader();
                if (loader == AndroidGameBootstrap.class.getClassLoader()) return false;
                prepareIntegerMouseInputBridge(loader, true, version1211);
                bridgeKind = "fabric-intermediary";
            } else if (version1211) {
                prepareIntegerMouseInputBridge(AndroidGameBootstrap.class.getClassLoader(), false, true);
                bridgeKind = "legacy-1.21.1";
            } else {
                try {
                    prepareNamedInputBridge();
                    bridgeKind = "named";
                } catch (ClassNotFoundException unavailable) {
                    try {
                        String baseVersion = System.getProperty("jay.minecraft.baseVersion");
                        prepareLegacyInputBridge("1.21.9".equals(baseVersion) || "1.21.10".equals(baseVersion));
                        bridgeKind = "legacy";
                    } catch (ClassNotFoundException olderClient) {
                        prepareIntegerMouseInputBridge(AndroidGameBootstrap.class.getClassLoader(), false, false);
                        bridgeKind = "legacy-1.20.1";
                    }
                }
            }
            Object liveMinecraft = minecraft();
            if (liveMinecraft != null) {
                minecraftExecute = accessible(liveMinecraft.getClass().getMethod(
                    "execute", Runnable.class));
            }
            inputBridgeReady = true;
            System.out.println("Jay input bridge ready: " + bridgeKind);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            inputBridgeFailed = true;
            System.err.println("Jay input bridge is unavailable: " + error);
            return false;
        }
    }

    private static void prepareGameplayState(Class<?> client, String mode, String progress,
                                             String destroying, String delay, String pause) {
        try {
            gameMode = accessible(client.getDeclaredField(mode));
            destroyProgress = accessible(gameMode.getType().getDeclaredField(progress));
            isDestroying = accessible(gameMode.getType().getDeclaredField(destroying));
            pauseGame = accessible(client.getDeclaredMethod(pause, boolean.class));
            destroyDelay = accessible(gameMode.getType().getDeclaredField(delay));
        } catch (ReflectiveOperationException unavailable) {
            System.err.println("Jay gameplay state: " + unavailable);
        }
    }

    private static void prepareMiningMesh(Class<?> client, String position, String renderer,
                                          String area, String lookup, String mesh) {
        if (gameMode == null) return;
        try {
            destroyBlockPos = accessible(gameMode.getType().getDeclaredField(position));
            levelRenderer = accessible(client.getDeclaredField(renderer));
            viewArea = accessible(levelRenderer.getType().getDeclaredField(area));
            renderSectionAt = accessible(viewArea.getType().getDeclaredMethod(lookup, destroyBlockPos.getType()));
            Field source = renderSectionAt.getReturnType().getDeclaredField(mesh);
            if (AtomicReference.class.isAssignableFrom(source.getType())) sectionMesh = accessible(source);
        } catch (ReflectiveOperationException unavailable) {
            // Renderer mods can supply different section metadata. Gameplay input remains usable.
            sectionMesh = null;
        }
    }

    // Read mutable Minecraft fields only on its own thread. The renderer publishes a
    // replacement mesh atomically when the changed section is ready to draw.
    private static void trackMinedSection(Object game, Object mode) throws ReflectiveOperationException {
        if (sectionMesh == null) return;
        Object area = viewArea.get(levelRenderer.get(game));
        Object section = area == null ? null : renderSectionAt.invoke(area, destroyBlockPos.get(mode));
        AtomicReference<?> ref = section == null ? null : (AtomicReference<?>)sectionMesh.get(section);
        Object mesh = ref == null ? null : ref.get();
        MiningMesh previous = minedMesh;
        if (mesh == null) minedMesh = null;
        else if (previous == null || previous.source.get() != ref || previous.before.get() != mesh)
            minedMesh = new MiningMesh(ref, mesh);
    }

    private static final class MiningMesh {
        final WeakReference<AtomicReference<?>> source;
        final WeakReference<Object> before;

        MiningMesh(AtomicReference<?> source, Object before) {
            this.source = new WeakReference<>(source);
            this.before = new WeakReference<>(before);
        }

        boolean awaitingUpload() {
            AtomicReference<?> ref = source.get();
            return ref != null && ref.get() == before.get();
        }
    }

    /** Damage in thousandths. Minecraft clears the damage in the same tick as the break.
     * Its post-break cooldown distinguishes that transition from letting go or losing the target.
     * The overlay accepts the cooldown only after seeing active mining on the same hold. */
    public static synchronized int miningProgress() {
        if (!prepareInputBridge() || isDestroying == null) return -1;
        if (!miningSamplePending) {
            try {
                final Object game = minecraft();
                if (!(game instanceof java.util.concurrent.Executor)) return -1;
                miningSamplePending = true;
                // isDestroying, damage and cooldown are written at different points within
                // one client tick. Reading them on Android's drawing thread can mistake
                // a half-applied break for cancellation and lose its completed frame.
                ((java.util.concurrent.Executor)game).execute(() -> {
                    try {
                        lastMiningDamage = miningProgressOnGameThread();
                        lastMiningSampleAt = System.nanoTime();
                    } finally {
                        miningSamplePending = false;
                    }
                });
            } catch (ReflectiveOperationException | RuntimeException unavailable) {
                miningSamplePending = false;
                return -1;
            }
        }
        // A new long press (340 ms) must never inherit a sample from the previous one.
        if (System.nanoTime() - lastMiningSampleAt >= TimeUnit.MILLISECONDS.toNanos(200)) return -1;
        return lastMiningDamage;
    }

    /** Called at swap on the game thread, or from the executor for a Canvas-only backend. */
    public static int miningProgressOnGameThread() {
        if (!prepareInputBridge() || isDestroying == null) return -1;
        try {
            Object game = minecraft();
            Object mode = game == null ? null : gameMode.get(game);
            if (mode != null && screen(game) == null) {
                if (isDestroying.getBoolean(mode)) {
                    breakAwaitingMesh = false;
                    trackMinedSection(game, mode);
                    return Math.min(999, Math.max(0, Math.round(1000 * destroyProgress.getFloat(mode))));
                }
                if (breakAwaitingMesh || (destroyDelay != null && destroyDelay.getInt(mode) > 0)) {
                    // A slow terrain rebuild can outlast the game's short mining cooldown.
                    breakAwaitingMesh = minedMesh != null && minedMesh.awaitingUpload();
                    return breakAwaitingMesh ? -2 : 1000;
                }
            }
        } catch (ReflectiveOperationException error) {
            reportInputError(error);
        }
        minedMesh = null;
        breakAwaitingMesh = false;
        return -1;
    }

    public static boolean requestPause() {
        if (!prepareInputBridge() || pauseGame == null) return false;
        try {
            final Object game = minecraft();
            if (!(game instanceof java.util.concurrent.Executor) || screen(game) != null) return false;
            ((java.util.concurrent.Executor)game).execute(() -> {
                try {
                    if (screen(game) == null) pauseGame.invoke(game, false);
                } catch (ReflectiveOperationException error) { reportInputError(error); }
            });
            return true;
        } catch (ReflectiveOperationException error) { return false; }
    }

    /** Minecraft 26.1 and newer ship unobfuscated client class and member names. */
    private static void prepareNamedInputBridge() throws ReflectiveOperationException {
        Class<?> minecraftType = Class.forName("net.minecraft.client.Minecraft");
        prepareGameplayState(minecraftType, "gameMode", "destroyProgress", "isDestroying", "destroyDelay", "pauseGame");
        prepareMiningMesh(minecraftType, "destroyBlockPos", "levelRenderer", "viewArea", "getRenderSectionAt", "sectionMesh");
        Class<?> mouseType = Class.forName("net.minecraft.client.MouseHandler");
        Class<?> keyboardType = Class.forName("net.minecraft.client.KeyboardHandler");
        Class<?> windowType = Class.forName("com.mojang.blaze3d.platform.Window");
        minecraftInstanceMethod = accessible(minecraftType.getDeclaredMethod("getInstance"));
        minecraftMouse = accessible(minecraftType.getDeclaredField("mouseHandler"));
        minecraftKeyboard = accessible(minecraftType.getDeclaredField("keyboardHandler"));
        minecraftWindow = accessible(minecraftType.getDeclaredField("window"));
        try {
            minecraftScreen = accessible(minecraftType.getDeclaredField("screen"));
        } catch (NoSuchFieldException movedIntoGui) {
            Class<?> guiType = Class.forName("net.minecraft.client.gui.Gui");
            minecraftGui = accessible(minecraftType.getDeclaredField("gui"));
            guiScreen = accessible(guiType.getDeclaredMethod("screen"));
        }
        minecraftHitResult = accessible(minecraftType.getDeclaredField("hitResult"));
        mouseX = accessible(mouseType.getDeclaredField("xpos"));
        mouseY = accessible(mouseType.getDeclaredField("ypos"));
        try {
            windowHandle = accessible(windowType.getDeclaredMethod("getWindow"));
        } catch (NoSuchMethodException renamedHandle) {
            windowHandle = accessible(windowType.getDeclaredMethod("handle"));
        }
        windowWidth = accessible(windowType.getDeclaredMethod("getScreenWidth"));
        windowHeight = accessible(windowType.getDeclaredMethod("getScreenHeight"));
        windowGuiScale = optionalMethod(windowType, "getGuiScale");
        try {
            mouseMove = accessible(mouseType.getDeclaredMethod(
                "onMove", long.class, double.class, double.class));
        } catch (NoSuchMethodException newerRelativeMouseEvents) {
            mouseMove = accessible(mouseType.getDeclaredMethod(
                "onMove", long.class, double.class, double.class,
                double.class, double.class));
            mouseMoveHasDeltas = true;
        }
        try {
            Class<?> mouseInputType = Class.forName(
                "com.mojang.blaze3d.platform.InputConstants$Key");
            mouseButton = accessible(mouseType.getDeclaredMethod(
                "onPress", long.class, mouseInputType, int.class));
            prepareNamedMouseInputFactory(mouseInputType);
        } catch (NoSuchMethodException newerMouseEvents) {
            Class<?> mouseButtonInfo = Class.forName(
                "net.minecraft.client.input.MouseButtonInfo");
            mouseButton = accessible(mouseType.getDeclaredMethod(
                "onButton", long.class, mouseButtonInfo, int.class));
            mouseInput = accessible(mouseButtonInfo.getDeclaredConstructor(int.class, int.class));
            // Both GLFW and SDL clients have this callback. Translate only SDL button numbers.
            oneBasedMouseButtons = System.getProperty("org.lwjgl.sdl.libname") != null;
        }
        mouseScroll = accessible(mouseType.getDeclaredMethod(
            "onScroll", long.class, double.class, double.class));
        try {
            keyboardKey = accessible(keyboardType.getDeclaredMethod(
                "keyPress", long.class, int.class, int.class, int.class, int.class));
        } catch (NoSuchMethodException newerKeyEvents) {
            Class<?> keyEventType = Class.forName("net.minecraft.client.input.KeyEvent");
            keyEvent = accessible(keyEventType.getDeclaredConstructor(
                int.class, int.class, int.class));
            keyboardKey = accessible(keyboardType.getDeclaredMethod(
                "keyPress", long.class, int.class, keyEventType));
        }
        try {
            keyboardChar = accessible(keyboardType.getDeclaredMethod(
                "charTyped", long.class, int.class, int.class));
        } catch (NoSuchMethodException newerCharacterEvents) {
            Class<?> characterEventType = Class.forName(
                "net.minecraft.client.input.CharacterEvent");
            characterEvent = accessible(characterEventType.getDeclaredConstructor(int.class));
            keyboardChar = accessible(keyboardType.getDeclaredMethod(
                "charTyped", long.class, characterEventType));
        }
        startAttack = accessible(minecraftType.getDeclaredMethod("startAttack"));
        startUseItem = accessible(minecraftType.getDeclaredMethod("startUseItem"));
        blockHitType = Class.forName("net.minecraft.world.phys.BlockHitResult");

        try {
            Class<?> screenType = Class.forName("net.minecraft.client.gui.screens.Screen");
            Class<?> eventHandlerType = Class.forName(
                "net.minecraft.client.gui.components.events.AbstractContainerEventHandler");
            containerScreenType = Class.forName(
                "net.minecraft.client.gui.screens.inventory.AbstractContainerScreen");
            Class<?> slotType = Class.forName("net.minecraft.world.inventory.Slot");
            Class<?> itemStackType = Class.forName("net.minecraft.world.item.ItemStack");
            screenWidth = accessible(screenType.getDeclaredField("width"));
            screenHeight = accessible(screenType.getDeclaredField("height"));
            screenFocused = accessible(eventHandlerType.getDeclaredField("focused"));
            editBoxName = "net.minecraft.client.gui.components.EditBox";
            multilineEditBoxName = "net.minecraft.client.gui.components.MultiLineEditBox";
            editorHitTestName = "isMouseOver";
            containerHoveredSlot = slotAtMethod(containerScreenType, slotType);
            // Named Mojang mappings expose the menu slot identity as Slot.index. This is
            // distinct from Slot.slot, which is the backing Container index.
            slotId = accessible(slotType.getDeclaredField("index"));
            slotGetItem = accessible(slotType.getDeclaredMethod("getItem"));
            itemStackGetCount = accessible(itemStackType.getDeclaredMethod("getCount"));
            try {
                Class<?> input;
                try { input = Class.forName("net.minecraft.world.inventory.ContainerInput"); }
                catch (ClassNotFoundException older) { input = Class.forName("net.minecraft.world.inventory.ClickType"); }
                containerSlotClicked = accessible(containerScreenType.getDeclaredMethod(
                    "slotClicked", slotType, int.class, int.class, input));
                pickupClickType = input.getField("PICKUP").get(null);
                pickupAllClickType = input.getField("PICKUP_ALL").get(null);
            } catch (ReflectiveOperationException unavailable) {
                // Basic inventory input can still use the window's mouse callbacks.
            }
        } catch (ReflectiveOperationException optionalInventoryApiUnavailable) {
            // Basic movement, camera, menus and ordinary inventory clicks must keep working
            // when a future client changes only its optional exact-stack-splitting API.
            containerScreenType = null;
            System.err.println("Jay exact inventory splitting is unavailable: " +
                optionalInventoryApiUnavailable);
        }
    }

    private static void prepareNamedMouseInputFactory(Class<?> keyType)
        throws ReflectiveOperationException {
        Class<?> typeClass = Class.forName("com.mojang.blaze3d.platform.InputConstants$Type");
        Object mouseType = null;
        for (Object candidate : typeClass.getEnumConstants()) {
            if (((Enum<?>)candidate).name().equals("MOUSE")) {
                mouseType = candidate;
                break;
            }
        }
        if (mouseType == null) throw new NoSuchFieldException("InputConstants.Type.MOUSE");
        for (Method method : typeClass.getDeclaredMethods()) {
            Class<?>[] parameters = method.getParameterTypes();
            if (parameters.length == 1 && parameters[0] == int.class &&
                keyType.isAssignableFrom(method.getReturnType())) {
                mouseInputFactory = accessible(method);
                mouseInputFactoryOwner = mouseType;
                return;
            }
        }
        throw new NoSuchMethodException("InputConstants.Type mouse key factory");
    }

    private static void prepareLegacyInputBridge(boolean uses1219Mappings) throws ReflectiveOperationException {
            Class<?> minecraftType = Class.forName(uses1219Mappings ? "fzz" : "gfj");
            prepareGameplayState(minecraftType, "q", "f", "i", "h", "b");
            prepareMiningMesh(minecraftType, "d", "e", "w", "a", "c");
            Class<?> mouseInputType = Class.forName(uses1219Mappings ? "gtj" : "gzd");

            minecraftInstance = accessible(minecraftType.getDeclaredField("A"));
            minecraftMouse = accessible(minecraftType.getDeclaredField("n"));
            minecraftKeyboard = accessible(minecraftType.getDeclaredField("o"));
            minecraftWindow = accessible(minecraftType.getDeclaredField("O"));
            minecraftScreen = accessible(minecraftType.getDeclaredField("x"));
            minecraftHitResult = accessible(minecraftType.getDeclaredField("u"));
            Class<?> mouseType = minecraftMouse.getType();
            Class<?> keyboardType = minecraftKeyboard.getType();
            Class<?> windowType = minecraftWindow.getType();
            mouseX = accessible(mouseType.getDeclaredField(uses1219Mappings ? "i" : "h"));
            mouseY = accessible(mouseType.getDeclaredField(uses1219Mappings ? "j" : "i"));
            windowHandle = accessible(windowType.getDeclaredMethod("h"));
            windowWidth = accessible(windowType.getDeclaredMethod("m"));
            windowHeight = accessible(windowType.getDeclaredMethod("n"));
            windowGuiScale = optionalMethod(windowType, "s");
            mouseMove = accessible(mouseType.getDeclaredMethod(
                "b", long.class, double.class, double.class));
            mouseButton = accessible(mouseType.getDeclaredMethod(
                "a", long.class, mouseInputType, int.class));
            mouseInput = accessible(mouseInputType.getDeclaredConstructor(int.class, int.class));
            mouseScroll = accessible(mouseType.getDeclaredMethod(
                "c", long.class, double.class, double.class));
            keyboardKey = accessible(keyboardType.getDeclaredMethod(
                "a", long.class, int.class, int.class, int.class, int.class));
            keyboardChar = accessible(keyboardType.getDeclaredMethod(
                "a", long.class, int.class, int.class));
            startAttack = accessible(minecraftType.getDeclaredMethod(uses1219Mappings ? "bs" : "bu"));
            startUseItem = accessible(minecraftType.getDeclaredMethod(uses1219Mappings ? "bt" : "bv"));
            blockHitType = Class.forName(uses1219Mappings ? "fod" : "fti");
            Class<?> screenType = Class.forName(uses1219Mappings ? "gmj" : "gsb");
            containerScreenType = Class.forName(uses1219Mappings ? "gnq" : "gti");
            Class<?> slotType = Class.forName(uses1219Mappings ? "dfe" : "dji");
            Class<?> itemStackType = Class.forName(uses1219Mappings ? "dhp" : "dlt");
            Class<?> clickType = Class.forName(uses1219Mappings ? "ddr" : "dhu");
            screenWidth = accessible(screenType.getDeclaredField("o"));
            screenHeight = accessible(screenType.getDeclaredField("p"));
            screenFocused = focusedListenerField(screenType);
            editBoxName = uses1219Mappings ? "gdy" : "gjn";
            multilineEditBoxName = uses1219Mappings ? "gei" : "gjx";
            editorHitTestName = "a_";
            containerHoveredSlot = accessible(containerScreenType.getDeclaredMethod(
                "b", double.class, double.class));
            containerSlotClicked = accessible(containerScreenType.getDeclaredMethod(
                "a", slotType, int.class, int.class, clickType));
            slotId = accessible(slotType.getDeclaredField("d"));
            slotGetItem = accessible(slotType.getDeclaredMethod("g"));
            itemStackCount = accessible(itemStackType.getDeclaredField(uses1219Mappings ? "q" : "r"));
            pickupClickType = accessible(clickType.getDeclaredField("a")).get(null);
            pickupAllClickType = accessible(clickType.getDeclaredField("g")).get(null);
    }

    /** Integer-button GLFW clients, using official or Fabric intermediary names. */
    private static void prepareIntegerMouseInputBridge(ClassLoader loader, boolean intermediary, boolean version1211) throws ReflectiveOperationException {
            Class<?> minecraftType = Class.forName(intermediary ? "net.minecraft.class_310" : (version1211 ? "fgo" : "enn"), false, loader);
            prepareGameplayState(minecraftType, intermediary ? "field_1761" : (version1211 ? "q" : "r"), intermediary ? "field_3715" : "f", intermediary ? "field_3717" : "i", intermediary ? "field_3716" : "h", intermediary ? "method_20539" : (version1211 ? "b" : "c"));
            prepareMiningMesh(minecraftType, intermediary ? "field_3714" : "d", intermediary ? "field_1769" : "f", intermediary ? "field_4112" : (version1211 ? "y" : "D"), intermediary ? "method_3323" : "a", intermediary ? "field_4459" : "c");
            Class<?> mouseType = Class.forName(intermediary ? "net.minecraft.class_312" : (version1211 ? "fgp" : "eno"), false, loader);
            Class<?> keyboardType = Class.forName(intermediary ? "net.minecraft.class_309" : (version1211 ? "fgn" : "enm"), false, loader);
            Class<?> windowType = Class.forName(intermediary ? "net.minecraft.class_1041" : (version1211 ? "fam" : "ehn"), false, loader);

            minecraftInstance = accessible(minecraftType.getDeclaredField(intermediary ? "field_1700" : (version1211 ? "E" : "F")));
            minecraftMouse = accessible(minecraftType.getDeclaredField(intermediary ? "field_1729" : "n"));
            minecraftKeyboard = accessible(minecraftType.getDeclaredField(intermediary ? "field_1774" : "o"));
            minecraftWindow = accessible(minecraftType.getDeclaredField(intermediary ? "field_1704" : "Q"));
            minecraftScreen = accessible(minecraftType.getDeclaredField(intermediary ? "field_1755" : (version1211 ? "y" : "z")));
            minecraftHitResult = accessible(minecraftType.getDeclaredField(intermediary ? "field_1765" : (version1211 ? "v" : "w")));
            mouseX = accessible(mouseType.getDeclaredField(intermediary ? "field_1795" : (version1211 ? "f" : "e")));
            mouseY = accessible(mouseType.getDeclaredField(intermediary ? "field_1794" : (version1211 ? "g" : "f")));
            windowHandle = accessible(windowType.getDeclaredMethod(intermediary ? "method_4490" : (version1211 ? "j" : "i")));
            windowWidth = accessible(windowType.getDeclaredMethod(intermediary ? "method_4480" : (version1211 ? "n" : "m")));
            windowHeight = accessible(windowType.getDeclaredMethod(intermediary ? "method_4507" : (version1211 ? "o" : "n")));
            windowGuiScale = optionalMethod(windowType, intermediary ? "method_4495" : (version1211 ? "t" : "s"));
            mouseMove = accessible(mouseType.getDeclaredMethod(intermediary ? "method_1600" : "b", long.class, double.class, double.class));
            mouseButton = accessible(mouseType.getDeclaredMethod(intermediary ? "method_1601" : "a", long.class, int.class, int.class, int.class));
            legacyIntegerMouseButtons = true;
            mouseScroll = accessible(mouseType.getDeclaredMethod(intermediary ? "method_1598" : "a", long.class, double.class, double.class));
            keyboardKey = accessible(keyboardType.getDeclaredMethod(intermediary ? "method_1466" : "a", long.class, int.class, int.class, int.class, int.class));
            keyboardChar = accessible(keyboardType.getDeclaredMethod(intermediary ? "method_1457" : "a", long.class, int.class, int.class));
            startAttack = accessible(minecraftType.getDeclaredMethod(intermediary ? "method_1536" : (version1211 ? "bl" : "bj")));
            startUseItem = accessible(minecraftType.getDeclaredMethod(intermediary ? "method_1583" : (version1211 ? "bm" : "bs")));
            blockHitType = Class.forName(intermediary ? "net.minecraft.class_3965" : (version1211 ? "ewy" : "eee"), false, loader);
            Class<?> screenType = Class.forName(intermediary ? "net.minecraft.class_437" : (version1211 ? "fod" : "euq"), false, loader);
            Class<?> eventHandlerType = Class.forName(intermediary ? "net.minecraft.class_362" : (version1211 ? "fkg" : "eqr"), false, loader);
            containerScreenType = Class.forName(intermediary ? "net.minecraft.class_465" : (version1211 ? "fot" : "evp"), false, loader);
            Class<?> slotType = Class.forName(intermediary ? "net.minecraft.class_1735" : (version1211 ? "crq" : "ccx"), false, loader);
            Class<?> itemStackType = Class.forName(intermediary ? "net.minecraft.class_1799" : (version1211 ? "cuq" : "cfz"), false, loader);
            Class<?> clickType = Class.forName(intermediary ? "net.minecraft.class_1713" : (version1211 ? "cqe" : "cbo"), false, loader);
            screenWidth = accessible(screenType.getDeclaredField(intermediary ? "field_22789" : (version1211 ? "m" : "g")));
            screenHeight = accessible(screenType.getDeclaredField(intermediary ? "field_22790" : (version1211 ? "n" : "h")));
            screenFocused = accessible(eventHandlerType.getDeclaredField(intermediary ? "field_22780" : "a"));
            editBoxName = intermediary ? "net.minecraft.class_342" : (version1211 ? "fiv" : "epr");
            multilineEditBoxName = intermediary ? "net.minecraft.class_7529" : (version1211 ? "fje" : "epy");
            editorHitTestName = intermediary ? "method_25405" : (version1211 ? "c" : "a_");
            containerHoveredSlot = slotAtMethod(containerScreenType, slotType);
            containerSlotClicked = accessible(containerScreenType.getDeclaredMethod(intermediary ? "method_2383" : "a", slotType, int.class, int.class, clickType));
            slotId = accessible(slotType.getDeclaredField(intermediary ? "field_7874" : (version1211 ? "d" : "e")));
            slotGetItem = accessible(slotType.getDeclaredMethod(intermediary ? "method_7677" : (version1211 ? "g" : "e")));
            itemStackCount = accessible(itemStackType.getDeclaredField(intermediary ? "field_8031" : (version1211 ? "o" : "s")));
            pickupClickType = accessible(clickType.getDeclaredField(intermediary ? "field_7790" : "a")).get(null);
            pickupAllClickType = accessible(clickType.getDeclaredField(intermediary ? "field_7793" : "g")).get(null);
    }

    private static <T extends java.lang.reflect.AccessibleObject> T accessible(T value) {
        value.setAccessible(true);
        return value;
    }

    private static Method optionalMethod(Class<?> type, String name, Class<?>... parameters) {
        try {
            return accessible(type.getDeclaredMethod(name, parameters));
        } catch (NoSuchMethodException unavailable) {
            return null;
        }
    }

    private static Method slotAtMethod(Class<?> containerType, Class<?> slotType)
        throws NoSuchMethodException {
        for (Method method : containerType.getDeclaredMethods()) {
            Class<?>[] parameters = method.getParameterTypes();
            if (!Modifier.isStatic(method.getModifiers()) && parameters.length == 2 &&
                parameters[0] == double.class && parameters[1] == double.class &&
                slotType.isAssignableFrom(method.getReturnType()))
                return accessible(method);
        }
        throw new NoSuchMethodException("container slot at coordinates");
    }

    private static Field focusedListenerField(Class<?> screenType) throws NoSuchFieldException {
        Field focused = null;
        for (Class<?> type = screenType; type != null; type = type.getSuperclass()) {
            Field interfaceField = null;
            int interfaceFields = 0;
            boolean hasBooleanState = false;
            for (Field field : type.getDeclaredFields()) {
                if (Modifier.isStatic(field.getModifiers())) continue;
                if (field.getType().isInterface()) {
                    interfaceField = field;
                    interfaceFields++;
                } else if (field.getType() == boolean.class) {
                    hasBooleanState = true;
                }
            }
            // AbstractContainerEventHandler owns exactly the focused GuiEventListener and an
            // isDragging flag. This structural match works for named and obfuscated clients and
            // avoids confusing Screen's unrelated narrator/list widgets with the focused editor.
            if (interfaceFields == 1 && hasBooleanState) focused = accessible(interfaceField);
        }
        if (focused != null) return focused;
        throw new NoSuchFieldException("focused GUI listener");
    }

    private static Object minecraft() throws ReflectiveOperationException {
        return minecraftInstanceMethod != null
            ? minecraftInstanceMethod.invoke(null)
            : minecraftInstance.get(null);
    }

    private static Object mouseInput(int button) throws ReflectiveOperationException {
        return mouseInputFactory != null
            ? mouseInputFactory.invoke(mouseInputFactoryOwner, button)
            : mouseInput.newInstance(button, 0);
    }

    private static void pressMouse(Object mouse, long window, int button, int action)
        throws ReflectiveOperationException {
        if (legacyIntegerMouseButtons)
            mouseButton.invoke(mouse, window, button, action, 0);
        else
            mouseButton.invoke(mouse, window,
                mouseInput(oneBasedMouseButtons ? button + 1 : button), action);
    }

    private static Object window(Object minecraft) throws ReflectiveOperationException {
        return minecraftWindow.get(minecraft);
    }

    static Object touchClient() throws ReflectiveOperationException {
        return prepareInputBridge() ? minecraft() : null;
    }

    static Object screen(Object minecraft) throws ReflectiveOperationException {
        return guiScreen != null
            ? guiScreen.invoke(minecraftGui.get(minecraft))
            : minecraftScreen.get(minecraft);
    }

    private static long handle(Object window) throws ReflectiveOperationException {
        return (Long)windowHandle.invoke(window);
    }

    private static void moveMouse(Object mouse, long window, double x, double y,
                                  double deltaX, double deltaY)
        throws ReflectiveOperationException {
        if (mouseMoveHasDeltas)
            mouseMove.invoke(mouse, window, x, y, deltaX, deltaY);
        else
            mouseMove.invoke(mouse, window, x, y);
    }

    public static boolean dispatchPointer(float normalizedX, float normalizedY, int clicks) {
        if (clicks >= 101 && clicks <= 103) return TouchPick.dispatch(normalizedX, normalizedY, clicks);
        if (!prepareInputBridge()) return false;
        try {
            final Object minecraft = minecraft();
            if (minecraft == null) return false;
            final float queuedX = normalizedX;
            final float queuedY = normalizedY;
            final int queuedClicks = clicks;
            // The bridge can be prepared while Minecraft is still constructing its singleton.
            // Resolve the executor again on the first real event instead of permanently falling
            // back to running UI callbacks on Android's foreign thread.
            if (minecraftExecute == null) {
                minecraftExecute = accessible(minecraft.getClass().getMethod(
                    "execute", Runnable.class));
            }
            if (minecraftExecute != null) {
                minecraftExecute.invoke(minecraft, new Runnable() {
                    @Override public void run() {
                        try {
                            dispatchPointerNow(minecraft, queuedX, queuedY, queuedClicks);
                        } catch (ReflectiveOperationException | RuntimeException error) {
                            reportInputError(error);
                        }
                    }
                });
                return true;
            }
            dispatchPointerNow(minecraft, normalizedX, normalizedY, clicks);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    private static void dispatchPointerNow(Object minecraft, float normalizedX,
                                           float normalizedY, int clicks)
        throws ReflectiveOperationException {
            Object window = window(minecraft);
            Object mouse = minecraftMouse.get(minecraft);
            if (window == null || mouse == null) return;
            double x = Math.max(0.0, Math.min(1.0, normalizedX)) * (Integer)windowWidth.invoke(window);
            double y = Math.max(0.0, Math.min(1.0, normalizedY)) * (Integer)windowHeight.invoke(window);
            long handle = handle(window);
            // The native cursor callback is queued by Minecraft. Keep its state in sync now so a
            // press and release from the same Android gesture use the new position immediately.
            mouseX.setDouble(mouse, x);
            mouseY.setDouble(mouse, y);
            moveMouse(mouse, handle, x, y, 0.0, 0.0);
            for (int index = 0; index < clicks; index++) {
                if (screen(minecraft) == null) {
                    Object hitResult = minecraftHitResult.get(minecraft);
                    if (hitResult != null && blockHitType.isInstance(hitResult))
                        startUseItem.invoke(minecraft);
                    else
                        startAttack.invoke(minecraft);
                } else {
                    pressMouse(mouse, handle, 0, 1);
                    pressMouse(mouse, handle, 0, 0);
                }
            }
    }

    /** Returns (slot id + 1) in the high bits and the live count in the low byte. */
    public static int inventoryStackCount(float normalizedX, float normalizedY) {
        if (!prepareInputBridge()) return -1;
        try {
            final Object minecraft = minecraft();
            if (minecraft == null || containerScreenType == null) return -1;
            // Ordinary menu taps never need a slot lookup. Waiting for the render
            // thread here can otherwise stall the Android UI while a world loads.
            final Object container = screen(minecraft);
            if (!containerScreenType.isInstance(container)) return -1;
            if (minecraftExecute == null) {
                minecraftExecute = accessible(minecraft.getClass().getMethod(
                    "execute", Runnable.class));
            }
            if (minecraftExecute == null)
                return inventoryStackCountNow(minecraft, normalizedX, normalizedY);

            FutureTask<Integer> query = new FutureTask<>(() -> {
                try {
                    return screen(minecraft) == container
                        ? inventoryStackCountNow(minecraft, normalizedX, normalizedY) : -1;
                } catch (ReflectiveOperationException | RuntimeException error) {
                    reportInputError(error);
                    return -1;
                }
            });
            minecraftExecute.invoke(minecraft, query);
            try {
                return query.get(250, TimeUnit.MILLISECONDS);
            } catch (InterruptedException interrupted) {
                query.cancel(false);
                Thread.currentThread().interrupt();
                return -1;
            } catch (ExecutionException | TimeoutException unavailable) {
                query.cancel(false);
                reportInputError(unavailable);
                return -1;
            }
        } catch (ReflectiveOperationException | RuntimeException error) {
            reportInputError(error);
            return -1;
        }
    }

    /** Current Minecraft GUI scale, cached while transitioning from a menu into gameplay. */
    public static int guiScale() {
        if (!prepareInputBridge()) return lastGuiScale;
        try {
            Object minecraft = minecraft();
            Object active = minecraft == null ? null : screen(minecraft);
            Object liveWindow = minecraft == null ? null : window(minecraft);
            // Window exposes the scale even when no Screen is open. This is required by the
            // legacy GameActivity path, whose touch overlay becomes visible only after the
            // title menu has closed and therefore cannot rely on a cached Screen width.
            if (liveWindow != null && windowGuiScale != null) {
                try {
                    Object rawScale = windowGuiScale.invoke(liveWindow);
                    if (rawScale instanceof Number) {
                        double scale = ((Number)rawScale).doubleValue();
                        if (Double.isFinite(scale) && scale >= 1.0)
                            lastGuiScale = Math.max(1, (int)Math.round(scale));
                    }
                } catch (ReflectiveOperationException | RuntimeException unavailable) {
                    // Fall through to the Screen/physical-width ratio used by older clients.
                }
            }
            if (active != null && liveWindow != null) {
                int logicalWidth = screenWidth.getInt(active);
                int physicalWidth = (Integer)windowWidth.invoke(liveWindow);
                if (logicalWidth > 0 && physicalWidth > 0)
                    lastGuiScale = Math.max(1,
                        (int)Math.round(physicalWidth / (double)logicalWidth));
            }
            return lastGuiScale;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return lastGuiScale;
        }
    }

    private static int inventoryStackCountNow(Object minecraft, float normalizedX,
                                              float normalizedY)
        throws ReflectiveOperationException {
        Object screen = screen(minecraft);
        if (containerScreenType == null || !containerScreenType.isInstance(screen)) return -1;
        double x = Math.max(0.0, Math.min(1.0, normalizedX)) * screenWidth.getInt(screen);
        double y = Math.max(0.0, Math.min(1.0, normalizedY)) * screenHeight.getInt(screen);
        Object slot = containerHoveredSlot.invoke(screen, x, y);
        if (slot == null) return -1;
        Object stack = slotGetItem.invoke(slot);
        int id = slotId.getInt(slot);
        if (id < 0 || id > 0x7ffffe) return -1;
        if (stack == null) return (id + 1) << 8;
        int count = itemStackGetCount != null
            ? (Integer)itemStackGetCount.invoke(stack)
            : itemStackCount.getInt(stack);
        return ((id + 1) << 8) | Math.min(255, Math.max(0, count));
    }

    /** Picks an exact quantity from a slot using Minecraft's own synchronized click path. */
    public static boolean dispatchInventorySplit(float normalizedX, float normalizedY, int requested) {
        if (!prepareInputBridge()) return false;
        try {
            final Object minecraft = minecraft();
            if (minecraft == null) return false;
            if (minecraftExecute == null) {
                minecraftExecute = accessible(minecraft.getClass().getMethod(
                    "execute", Runnable.class));
            }
            if (minecraftExecute != null) {
                final float queuedX = normalizedX;
                final float queuedY = normalizedY;
                final int queuedRequested = requested;
                minecraftExecute.invoke(minecraft, new Runnable() {
                    @Override public void run() {
                        try {
                            dispatchInventorySplitNow(minecraft, queuedX, queuedY, queuedRequested);
                        } catch (ReflectiveOperationException | RuntimeException error) {
                            reportInputError(error);
                        }
                    }
                });
                return true;
            }
            return dispatchInventorySplitNow(minecraft, normalizedX, normalizedY, requested);
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    private static boolean dispatchInventorySplitNow(Object minecraft, float normalizedX,
                                                     float normalizedY, int requested)
        throws ReflectiveOperationException {
        Object screen = screen(minecraft);
        if (containerScreenType == null || !containerScreenType.isInstance(screen)) return false;
        double x = Math.max(0.0, Math.min(1.0, normalizedX)) * screenWidth.getInt(screen);
        double y = Math.max(0.0, Math.min(1.0, normalizedY)) * screenHeight.getInt(screen);
        Object slot = containerHoveredSlot.invoke(screen, x, y);
        if (slot == null) return false;
        if (requested == -1 && containerSlotClicked != null && pickupClickType != null) {
            containerSlotClicked.invoke(screen, slot, slotId.getInt(slot), 1, pickupClickType);
            return true;
        }
        if (requested == 0) {
            if (containerSlotClicked == null || pickupAllClickType == null) return false;
            containerSlotClicked.invoke(screen, slot, slotId.getInt(slot), 0, pickupAllClickType);
            return true;
        }
        Object stack = slotGetItem.invoke(slot);
        int total = stack == null ? 0 : Math.max(0, itemStackGetCount != null
            ? (Integer)itemStackGetCount.invoke(stack)
            : itemStackCount.getInt(stack));
        if (requested < -1) {
            if (total != 0 || containerSlotClicked == null || pickupClickType == null) return false;
            int index = slotId.getInt(slot);
            containerSlotClicked.invoke(screen, slot, index, 0, pickupClickType);
            Object restored = slotGetItem.invoke(slot);
            int restoredCount = itemStackGetCount != null ? (Integer)itemStackGetCount.invoke(restored)
                : itemStackCount.getInt(restored);
            if (restoredCount == -requested)
                containerSlotClicked.invoke(screen, slot, index, 1, pickupClickType);
            return true;
        }
        int selected = Math.max(1, Math.min(total, requested));
        if (total <= 0) return false;
        int half = (total + 1) / 2;
        int button = selected <= half ? 1 : 0;
        int picked = button == 1 ? half : total;
        if (containerSlotClicked == null || pickupClickType == null) {
            // Fall back to the screen mouse callbacks when direct slot input is unavailable.
            Object window = window(minecraft);
            Object mouse = minecraftMouse.get(minecraft);
            if (window == null || mouse == null) return false;
            double windowX = Math.max(0.0, Math.min(1.0, normalizedX)) *
                (Integer)windowWidth.invoke(window);
            double windowY = Math.max(0.0, Math.min(1.0, normalizedY)) *
                (Integer)windowHeight.invoke(window);
            long handle = handle(window);
            mouseX.setDouble(mouse, windowX);
            mouseY.setDouble(mouse, windowY);
            moveMouse(mouse, handle, windowX, windowY, 0.0, 0.0);
            pressMouse(mouse, handle, button, 1);
            pressMouse(mouse, handle, button, 0);
            for (int index = selected; index < picked; index++) {
                pressMouse(mouse, handle, 1, 1);
                pressMouse(mouse, handle, 1, 0);
            }
            return true;
        }
        int id = slotId.getInt(slot);
        // A half-stack selection takes one vanilla click, including odd-sized stacks.
        containerSlotClicked.invoke(screen, slot, id, button, pickupClickType);
        for (int index = selected; index < picked; index++)
            containerSlotClicked.invoke(screen, slot, id, 1, pickupClickType);
        return true;
    }

    /** True only while normal gameplay is aiming at a block that can be mined. */
    public static boolean isBlockTarget() {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            return minecraft != null
                && screen(minecraft) == null
                && blockHitType.isInstance(minecraftHitResult.get(minecraft));
        } catch (ReflectiveOperationException | RuntimeException error) {
            return false;
        }
    }

    /**
     * Returns 1 while ordinary first-person controls are active, 0 while a menu is open, and
     * -1 when this client version cannot be inspected. The native GLFW host must keep its
     * cursor-capture fallback in the last case instead of treating an unknown client as a menu.
     */
    public static int gameplayControlsState() {
        if (!prepareInputBridge()) return -1;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return -1;
            return screen(minecraft) == null &&
                (gameMode == null || gameMode.get(minecraft) != null) ? 1 : 0;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return -1;
        }
    }

    /** Reports whether the focused widget is a supported Minecraft text editor. */
    public static int textInputFocusState() {
        if (!prepareInputBridge()) return -1;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return -1;
            Object screen = screen(minecraft);
            return screen != null && focusedTextInput(screen) != null ? 1 : 0;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return -1;
        }
    }

    /** True only when the supplied normalized screen coordinate is over the focused editor. */
    public static boolean isTextInputAt(float normalizedX, float normalizedY) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object screen = screen(minecraft);
            if (screen == null) return false;
            Object editor = focusedTextInput(screen);
            if (editor == null) return false;
            Method hitTest = accessible(editor.getClass().getMethod(editorHitTestName, double.class, double.class));
            double x = Math.max(0.0, Math.min(1.0, normalizedX)) * screenWidth.getInt(screen);
            double y = Math.max(0.0, Math.min(1.0, normalizedY)) * screenHeight.getInt(screen);
            return Boolean.TRUE.equals(hitTest.invoke(editor, x, y));
        } catch (ReflectiveOperationException | RuntimeException error) {
            return false;
        }
    }

    private static Object focusedTextInput(Object screen) throws ReflectiveOperationException {
        if (screenFocused == null) return null;
        Object candidate = screenFocused.get(screen);
        return candidate != null && isEditorType(candidate.getClass(), editBoxName, multilineEditBoxName) ? candidate : null;
    }

    static boolean isEditorType(Class<?> candidate, String singleLine, String multiLine) {
        // World lists also have String and callback fields. Identify actual editors,
        // including modded subclasses, before asking whether the touch landed inside.
        for (Class<?> type = candidate; type != null; type = type.getSuperclass()) {
            String name = type.getName();
            if (name.equals(singleLine) || name.equals(multiLine)) return true;
        }
        return false;
    }

    public static boolean dispatchMouseButton(int button, int action) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object window = window(minecraft);
            Object mouse = minecraftMouse.get(minecraft);
            if (window == null || mouse == null) return false;
            pressMouse(mouse, handle(window), button, action);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    public static boolean dispatchKey(int key, int action) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object window = window(minecraft);
            Object keyboard = minecraftKeyboard.get(minecraft);
            if (window == null || keyboard == null) return false;
            if (keyEvent != null)
                keyboardKey.invoke(keyboard, handle(window), action,
                    keyEvent.newInstance(key, key, 0));
            else
                keyboardKey.invoke(keyboard, handle(window), key, key, action, 0);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    public static boolean dispatchScroll(double xOffset, double yOffset) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object window = window(minecraft);
            Object mouse = minecraftMouse.get(minecraft);
            if (window == null || mouse == null) return false;
            mouseScroll.invoke(mouse, handle(window), xOffset, yOffset);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    public static boolean dispatchChar(int codepoint) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object window = window(minecraft);
            Object keyboard = minecraftKeyboard.get(minecraft);
            if (window == null || keyboard == null) return false;
            if (characterEvent != null)
                keyboardChar.invoke(keyboard, handle(window),
                    characterEvent.newInstance(codepoint));
            else
                keyboardChar.invoke(keyboard, handle(window), codepoint, 0);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    public static boolean dispatchLook(float normalizedX, float normalizedY) {
        if (!prepareInputBridge()) return false;
        try {
            Object minecraft = minecraft();
            if (minecraft == null) return false;
            Object window = window(minecraft);
            Object mouse = minecraftMouse.get(minecraft);
            if (window == null || mouse == null) return false;
            double dx = normalizedX * (Integer)windowWidth.invoke(window);
            double dy = normalizedY * (Integer)windowHeight.invoke(window);
            moveMouse(mouse, handle(window), mouseX.getDouble(mouse) + dx,
                mouseY.getDouble(mouse) + dy, dx, dy);
            return true;
        } catch (ReflectiveOperationException | RuntimeException error) {
            return reportInputError(error);
        }
    }

    private static synchronized boolean reportInputError(Throwable error) {
        if (!inputDispatchErrorLogged) {
            inputDispatchErrorLogged = true;
            System.err.println("Jay input bridge dropped an event: " + error);
        }
        return false;
    }

    public static void main(String[] args) throws Exception {
        routeConsoleToLogcat();
        try {
            run(args);
        } catch (Throwable failure) {
            Throwable cause = failure;
            while (cause instanceof InvocationTargetException && cause.getCause() != null)
                cause = cause.getCause();
            cause.printStackTrace(System.err);
            if (cause instanceof Exception) throw (Exception)cause;
            if (cause instanceof Error) throw (Error)cause;
            throw new RuntimeException(cause);
        }
    }

    private static void run(String[] args) throws Exception {
        if (args.length == 0) throw new IllegalArgumentException("Minecraft main class is missing");
        if ("1.20.1".equals(System.getProperty("jay.minecraft.baseVersion"))
                && System.getProperty("max.bg.threads") == null) {
            // Terrain generation and chunk meshes share Minecraft's worker pool. Keep CPU
            // time available for the render thread, integrated server and Android compositor.
            int processors = Runtime.getRuntime().availableProcessors();
            System.setProperty("max.bg.threads", Integer.toString(Math.max(1, (processors - 1) / 2)));
        }
        if (args[0].startsWith("net.fabricmc.") && args[0].endsWith(".KnotClient")) {
            String base = System.getProperty("jay.minecraft.baseVersion");
            if ("1.20.1".equals(base) || "1.21.1".equals(base))
                fabricMainThread = Thread.currentThread();
            // Knot must share the parent's LWJGL classes. A second copy tries to load
            // the same JNI library and also loses the OpenGL provider installed below.
            StringJoiner libraries = new StringJoiner(File.pathSeparator);
            String previous = System.getProperty("fabric.systemLibraries", "");
            if (!previous.isEmpty()) libraries.add(previous);
            for (String entry : System.getProperty("java.class.path").split(File.pathSeparator)) {
                if (entry.contains("/org/lwjgl/") || entry.endsWith("/jay-runtime-probe.jar"))
                    libraries.add(entry);
            }
            System.setProperty("fabric.systemLibraries", libraries.toString());
        }
        if ("cpw.mods.bootstraplauncher.BootstrapLauncher".equals(args[0])) {
            // ModLauncher owns LWJGL in a module layer. Let that copy load the JNI
            // library and resolve GL through the Android renderer's GLX entry point.
            System.setProperty("org.lwjgl.opengl.libname", System.getProperty("jay.gl.library"));
            System.setProperty("org.lwjgl.opengl.explicitInit", "false");
        } else if (!Boolean.getBoolean("jay.lwjgl2")) {
            installGraphicsProvider();
        }

        String mainClass = args[0];
        String[] gameArgs = Arrays.copyOfRange(args, 1, args.length);
        try {
            Class.forName(mainClass).getMethod("main", String[].class).invoke(null, (Object)gameArgs);
        } catch (InvocationTargetException wrapped) {
            // Reflection otherwise hides Minecraft's real startup failure behind the generic
            // InvocationTargetException seen by the JNI host. Print and rethrow the underlying
            // exception so both logcat and Jay's launcher error identify the actionable cause.
            Throwable cause = wrapped.getCause() == null ? wrapped : wrapped.getCause();
            cause.printStackTrace(System.err);
            if (cause instanceof Exception) throw (Exception)cause;
            if (cause instanceof Error) throw (Error)cause;
            throw new RuntimeException(cause);
        }
    }
    private static void installGraphicsProvider() throws Exception {
        System.setProperty("org.lwjgl.opengl.explicitInit", "true");

        String lwjglPath = System.getProperty("org.lwjgl.libname");
        if (lwjglPath == null || lwjglPath.isEmpty())
            throw new IllegalStateException("Jay's LWJGL core library path is missing");
        // Load the JNI core from the Java application class loader before resolving any LWJGL
        // class. The native host has already opened it globally for dependency lookup; this call
        // establishes the class-loader association required by JNI native-method resolution.
        System.load(lwjglPath);

        Class<?> providerType = Class.forName("org.lwjgl.system.FunctionProvider");
        Class<?> sharedLibraryType = Class.forName("org.lwjgl.system.SharedLibrary");
        Class<?> windowApi;
        Method byteBufferLookup;
        Method textLookup;
        try {
            windowApi = Class.forName("org.lwjgl.sdl.SDLVideo");
            byteBufferLookup = windowApi.getMethod("SDL_GL_GetProcAddress", ByteBuffer.class);
            textLookup = windowApi.getMethod("SDL_GL_GetProcAddress", CharSequence.class);
        } catch (ClassNotFoundException unavailable) {
            windowApi = Class.forName("org.lwjgl.glfw.GLFW");
            byteBufferLookup = windowApi.getMethod("glfwGetProcAddress", ByteBuffer.class);
            textLookup = windowApi.getMethod("glfwGetProcAddress", CharSequence.class);
        }
        final Method byteBufferProcAddress = byteBufferLookup;
        final Method textProcAddress = textLookup;
        final String glLibraryPath = System.getProperty("jay.gl.library");
        if (glLibraryPath == null || glLibraryPath.isEmpty())
            throw new IllegalStateException("Jay's OpenGL compatibility library path is missing");
        InvocationHandler handler = (proxy, method, values) -> {
            if (method.getDeclaringClass() == Object.class) {
                if (method.getName().equals("toString")) return "Jay Android OpenGL provider";
                if (method.getName().equals("hashCode")) return System.identityHashCode(proxy);
                if (method.getName().equals("equals")) return proxy == values[0];
            }
            if (method.getName().equals("getName")) return "MobileGlues";
            if (method.getName().equals("getPath")) return glLibraryPath;
            if (method.getName().equals("address")) return 0L;
            // MobileGlues is owned by the Android host and must stay loaded for the process.
            if (method.getName().equals("free") || method.getName().equals("close")) return null;
            if (method.getName().equals("getFunctionAddress") && values != null && values.length == 1)
                return values[0] instanceof ByteBuffer
                    ? byteBufferProcAddress.invoke(null, values[0])
                    : textProcAddress.invoke(null, values[0]);
            throw new UnsupportedOperationException(method.toString());
        };
        Object provider = Proxy.newProxyInstance(
            providerType.getClassLoader(), new Class<?>[] { sharedLibraryType }, handler);
        Class<?> gl = Class.forName("org.lwjgl.opengl.GL");
        gl.getMethod("create", providerType).invoke(null, provider);
    }

}
