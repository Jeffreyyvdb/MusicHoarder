package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.UUID;
import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Before;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class SkipOutboxTest {

    @Rule
    public TemporaryFolder temp = new TemporaryFolder();

    private File file;
    private SkipOutbox outbox;

    @Before
    public void setUp() {
        file = new File(new File(temp.getRoot(), "files"), "skips.json");
        outbox = new SkipOutbox(file);
    }

    private static List<String> ids(JSONArray entries) {
        List<String> ids = new ArrayList<>();
        for (int i = 0; i < entries.length(); i++) ids.add(entries.optJSONObject(i).optString("id"));
        return ids;
    }

    @Test
    public void an_outbox_never_written_is_empty() {
        assertEquals(0, outbox.pending().length());
    }

    @Test
    public void a_skip_is_stored_with_the_contracts_fields_and_survives_a_restart() throws Exception {
        outbox.add("an-id", 12, "account-a", 1_763_337_600_000L, 31.5, "widget");

        JSONArray stored = new SkipOutbox(file).pending();
        assertEquals(1, stored.length());
        JSONObject entry = stored.getJSONObject(0);
        assertEquals(6, entry.length());
        assertEquals("an-id", entry.getString("id"));
        assertEquals(12, entry.getLong("songId"));
        assertEquals("account-a", entry.getString("accountId"));
        assertEquals(1_763_337_600_000L, entry.getLong("skippedAtMs"));
        assertEquals(31.5, entry.getDouble("positionSeconds"), 0);
        assertEquals("widget", entry.getString("source"));
    }

    @Test
    public void a_skip_made_now_gets_its_own_uuid_and_the_time() throws Exception {
        long before = System.currentTimeMillis();
        String first = outbox.add(1, "account-a", 2, "system");
        String second = outbox.add(1, "account-a", 2, "system");

        assertNotEquals(first, second);
        assertEquals(first, UUID.fromString(first).toString());
        assertEquals(Arrays.asList(first, second), ids(outbox.pending()));
        assertTrue(outbox.pending().getJSONObject(0).getLong("skippedAtMs") >= before);
    }

    @Test
    public void a_position_nobody_heard_is_stored_as_null() throws Exception {
        outbox.add("nan", 1, "account-a", 1, Double.NaN, "system");
        outbox.add("negative", 1, "account-a", 1, -1, "system");
        outbox.add("infinite", 1, "account-a", 1, Double.POSITIVE_INFINITY, "system");

        JSONArray stored = outbox.pending();
        assertEquals(3, stored.length());
        for (int i = 0; i < stored.length(); i++) assertTrue(stored.getJSONObject(i).isNull("positionSeconds"));
    }

    @Test
    public void only_the_newest_five_hundred_are_kept() {
        for (int i = 0; i <= SkipOutbox.CAPACITY; i++) outbox.add("skip-" + i, i, "account-a", 1, 1, "system");

        List<String> stored = ids(outbox.pending());
        assertEquals(SkipOutbox.CAPACITY, stored.size());
        assertEquals("skip-1", stored.get(0));
        assertEquals("skip-" + SkipOutbox.CAPACITY, stored.get(stored.size() - 1));
    }

    @Test
    public void clearing_by_id_forgets_those_and_only_those() {
        outbox.add("a", 1, "account-a", 1, 1, "system");
        outbox.add("b", 2, "account-a", 1, 1, "system");
        outbox.add("c", 3, "account-a", 1, 1, "system");

        outbox.forget(Arrays.asList("a", "c", "never-stored"));
        assertEquals(Collections.singletonList("b"), ids(outbox.pending()));

        outbox.forget(Collections.emptyList());
        assertEquals(Collections.singletonList("b"), ids(outbox.pending()));
    }

    @Test
    public void forgetting_all_leaves_nothing() {
        outbox.add("a", 1, "account-a", 1, 1, "system");

        outbox.forgetAll();

        assertEquals(0, outbox.pending().length());
    }

    @Test
    public void a_write_leaves_no_temp_file_behind() {
        outbox.add("a", 1, "account-a", 1, 1, "system");

        assertEquals(Collections.singletonList("skips.json"), Arrays.asList(file.getParentFile().list()));
    }

    @Test
    public void an_unreadable_file_is_empty_and_is_replaced() throws Exception {
        file.getParentFile().mkdirs();
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write("not json".getBytes(StandardCharsets.UTF_8));
        }
        assertEquals(0, outbox.pending().length());

        outbox.add("a", 1, "account-a", 1, 1, "system");
        assertEquals(Collections.singletonList("a"), ids(outbox.pending()));
    }
}
