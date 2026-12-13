package nz.work.minecraft.jay;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;

public final class WorldEditStateIndexTest {
    public static void main(String[] args) {
        Map<Object, Object> table = new LinkedHashMap<>();
        String[] properties = {"north", "east", "south", "west", "up", "down"};
        for (int bits = 0; bits < 64; bits++) {
            Map<String, Boolean> row = new LinkedHashMap<>();
            for (int i = 0; i < properties.length; i++)
                row.put(properties[i], (bits & (1 << i)) != 0);
            table.put(row, new Object());
        }
        Map<Object, Object> lookup = WorldEditStateIndex.forPopulation(table);
        require(lookup != table);
        for (Object raw : table.keySet()) {
            Map<?, ?> row = (Map<?, ?>) raw;
            Map<Object, Object> query = new LinkedHashMap<>();
            for (int i = properties.length - 1; i >= 0; i--)
                query.put(properties[i], row.get(properties[i]));
            for (String property : properties) {
                query.put(property, !((Boolean) row.get(property)));
                require(lookup.get(query) == table.get(query));
                query.put(property, row.get(property));
            }
            query.remove("north");
            require(lookup.get(query) == null);
            query.put("unknown", true);
            require(lookup.get(query) == null);
        }
        require(lookup.entrySet().equals(table.entrySet()));
        Map<Object, Object> empty = Collections.emptyMap();
        require(WorldEditStateIndex.forPopulation(empty) == empty);
        table.put(Collections.singletonMap("extra", null), new Object());
        require(WorldEditStateIndex.forPopulation(table) == table);
    }

    private static void require(boolean match) {
        if (!match) throw new AssertionError("Unexpected WorldEdit state lookup");
    }
}
