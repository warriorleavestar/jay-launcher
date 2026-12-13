package nz.work.minecraft.jay;

import java.util.AbstractMap;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

// A Map's hash is order-independent. Many combinations of the same boolean
// properties collide. Use a fixed property order for the transient neighbour lookup.
public final class WorldEditStateIndex extends AbstractMap<Object, Object> {
    private final Map<Object, Object> original;
    private final Object[] properties;
    private final Map<List<Object>, Object> states = new HashMap<>();

    private WorldEditStateIndex(Map<Object, Object> original, Map<?, ?> first) {
        this.original = original;
        this.properties = first.keySet().toArray();
    }

    public static Map<Object, Object> forPopulation(Map<Object, Object> states) {
        if (states.size() < 32) return states;
        Object first = states.keySet().iterator().next();
        if (!(first instanceof Map)) return states;
        WorldEditStateIndex index = new WorldEditStateIndex(states, (Map<?, ?>) first);
        for (Entry<Object, Object> entry : states.entrySet()) {
            List<Object> key = index.key(entry.getKey());
            if (key == null || entry.getValue() == null || index.states.put(key, entry.getValue()) != null)
                return states;
        }
        return index;
    }

    private List<Object> key(Object key) {
        if (!(key instanceof Map)) return null;
        Map<?, ?> row = (Map<?, ?>) key;
        if (row.size() != properties.length) return null;
        Object[] values = new Object[properties.length];
        for (int i = 0; i < properties.length; i++) {
            values[i] = row.get(properties[i]);
            if (values[i] == null) return null;
        }
        return Arrays.asList(values);
    }

    @Override public Object get(Object query) {
        List<Object> key = key(query);
        return key == null ? original.get(query) : states.get(key);
    }

    @Override public Set<Entry<Object, Object>> entrySet() {
        return original.entrySet();
    }
}
