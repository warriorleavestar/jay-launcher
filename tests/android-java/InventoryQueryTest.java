package nz.work.minecraft.jay;

import java.lang.reflect.Field;

public final class InventoryQueryTest {
    public static final class Game {
        public static final Game INSTANCE = new Game();
        public Object screen;
        Object switchTo;
        int submissions;
        public void execute(Runnable task) {
            submissions++;
            if (switchTo != null) screen = switchTo;
            task.run();
        }
    }
    public static final class Container {
        public int width = 100, height = 100;
        public Slot slot(double x, double y) { return x == 50 && y == 50 ? new Slot() : null; }
    }
    public static final class Slot {
        public int id = 3;
        public Stack getItem() { return new Stack(); }
    }
    public static final class Stack {
        public int count = 64;
    }

    private static void bind(String name, Object value) throws ReflectiveOperationException {
        Field field = AndroidGameBootstrap.class.getDeclaredField(name);
        field.setAccessible(true);
        field.set(null, value);
    }

    public static void main(String[] args) throws ReflectiveOperationException {
        bind("minecraftInstance", Game.class.getField("INSTANCE"));
        bind("minecraftScreen", Game.class.getField("screen"));
        bind("containerScreenType", Container.class);
        bind("screenWidth", Container.class.getField("width"));
        bind("screenHeight", Container.class.getField("height"));
        bind("containerHoveredSlot", Container.class.getMethod("slot", double.class, double.class));
        bind("slotId", Slot.class.getField("id"));
        bind("slotGetItem", Slot.class.getMethod("getItem"));
        bind("itemStackCount", Stack.class.getField("count"));
        bind("inputBridgeReady", true);

        Game game = Game.INSTANCE;
        game.screen = new Object();
        if (AndroidGameBootstrap.inventoryStackCount(.5f, .5f) != -1 || game.submissions != 0)
            throw new AssertionError("A normal menu tap waited for the Minecraft thread");
        game.screen = new Container();
        if (AndroidGameBootstrap.inventoryStackCount(.5f, .5f) != (4 << 8 | 64) || game.submissions != 1)
            throw new AssertionError("Expected slot 3, count 64, read on the client thread");
        game.switchTo = new Container();
        if (AndroidGameBootstrap.inventoryStackCount(.5f, .5f) != -1 || game.submissions != 2)
            throw new AssertionError("A delayed query returned a slot from a different container");
    }
}
