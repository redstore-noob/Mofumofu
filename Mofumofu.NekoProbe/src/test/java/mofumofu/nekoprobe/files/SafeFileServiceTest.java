package mofumofu.nekoprobe.files;

import mofumofu.nekoprobe.api.ApiException;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Map;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

public final class SafeFileServiceTest {
    @TempDir
    Path root;

    private SafeFileService service() {
        return new SafeFileService(root, root.resolve("state"));
    }

    @Test
    void createFileReturnsProtocolMutationShape() {
        Map<String, Object> created = service().create("config.txt", false, "hello");

        assertEquals("config.txt", created.get("path"));
        assertEquals(false, created.get("isDirectory"));
        assertTrue(created.get("revision") instanceof String revision && revision.length() == 64);
        assertNotNull(created.get("modifiedAt"));
    }

    @Test
    void createDirectoryReturnsDirectoryRevision() {
        Map<String, Object> created = service().create("config", true, null);

        assertEquals("config", created.get("path"));
        assertEquals(true, created.get("isDirectory"));
        assertTrue(created.get("revision").toString().startsWith("d_"));
    }

    @Test
    void renameReportsDestinationAsCurrentPath() {
        SafeFileService files = service();
        files.create("config", true, null);
        Map<String, Object> file = files.create("config/old.txt", false, "value");

        Map<String, Object> renamed = files.rename("config/old.txt", "config/new.txt",
                (String) file.get("revision"));

        assertEquals("config/new.txt", renamed.get("path"));
        assertEquals("config/new.txt", renamed.get("newPath"));
        assertEquals(false, renamed.get("isDirectory"));
    }

    @Test
    void renameDirectoryKeepsDirectoryRevision() {
        SafeFileService files = service();
        files.create("config", true, null);
        files.create("config/old", true, null);
        files.create("config/old/settings.txt", false, "value");

        Map<String, Object> renamed = files.rename("config/old", "config/new", null);

        assertEquals("config/new", renamed.get("path"));
        assertEquals(true, renamed.get("isDirectory"));
        assertTrue(renamed.get("revision").toString().startsWith("d_"));
    }

    @Test
    void directoryRevisionIsEnforcedWhenSuppliedAndOptionalWhenAbsent() {
        SafeFileService files = service();
        Map<String, Object> created = files.create("config", true, null);
        String staleRevision = (String) created.get("revision");
        files.create("config/extra.txt", false, "x");

        ApiException renameError = assertThrows(ApiException.class,
                () -> files.rename("config", "moved", staleRevision));
        assertEquals("revision_conflict", renameError.code());
        ApiException deleteError = assertThrows(ApiException.class,
                () -> files.delete("config", staleRevision));
        assertEquals("revision_conflict", deleteError.code());
        assertTrue(Files.exists(root.resolve("config/extra.txt")),
                "a stale revision must not delete the directory");

        // The Launcher never receives directory revisions from list(), so rename and
        // delete must work without one, and a fresh supplied revision must be accepted.
        Map<String, Object> renamed = files.rename("config", "moved", null);
        Map<String, Object> deleted = files.delete("moved", (String) renamed.get("revision"));
        assertEquals(true, deleted.get("deleted"));
        assertFalse(Files.exists(root.resolve("moved")));

        files.create("fresh", true, null);
        files.create("fresh/child.txt", false, "z");
        assertEquals(true, files.delete("fresh", null).get("deleted"));
        assertFalse(Files.exists(root.resolve("fresh")));
    }
}
