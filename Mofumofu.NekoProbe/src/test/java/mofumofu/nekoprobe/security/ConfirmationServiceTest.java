package mofumofu.nekoprobe.security;

import mofumofu.nekoprobe.api.ApiException;
import org.junit.jupiter.api.Test;

import java.time.Clock;
import java.time.Instant;
import java.time.ZoneOffset;
import java.util.Map;
import java.util.Set;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;

public final class ConfirmationServiceTest {
    private static final Instant NOW = Instant.parse("2026-12-26T00:00:00Z");
    private static final Clock CLOCK = Clock.fixed(NOW, ZoneOffset.UTC);

    @Test
    void unauthorizedConsumeAttemptDoesNotBurnTheConfirmation() {
        ConfirmationService service = new ConfirmationService("survival", CLOCK);
        AuthContext owner = new AuthContext("owner-token", Set.of("files"), false, NOW);
        AuthContext intruder = new AuthContext("other-token", Set.of("files"), false, NOW);

        ConfirmationService.Prepared prepared = service.prepare(owner, "file.delete", "files",
                Map.of("path", "config/a.txt", "expectedRevision", ""));
        ApiException denied = assertThrows(ApiException.class,
                () -> service.consume(prepared.confirmationId(), intruder));
        assertEquals(403, denied.status());

        ConfirmationService.Consumed consumed = service.consume(prepared.confirmationId(), owner);
        assertEquals("file.delete", consumed.action());
    }

    @Test
    void missingScopeConsumeAttemptDoesNotBurnTheConfirmation() {
        ConfirmationService service = new ConfirmationService("survival", CLOCK);
        AuthContext owner = new AuthContext("owner-token", Set.of("files"), false, NOW);
        AuthContext readOnly = new AuthContext("owner-token", Set.of("read"), false, NOW);

        ConfirmationService.Prepared prepared = service.prepare(owner, "file.delete", "files",
                Map.of("path", "config/a.txt", "expectedRevision", ""));
        ApiException denied = assertThrows(ApiException.class,
                () -> service.consume(prepared.confirmationId(), readOnly));
        assertEquals(403, denied.status());

        ConfirmationService.Consumed consumed = service.consume(prepared.confirmationId(), owner);
        assertEquals("file.delete", consumed.action());
    }
}
