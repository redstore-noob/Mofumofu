package mofumofu.nekoprobe.security;

import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.nio.file.Path;
import java.time.Clock;
import java.time.Instant;
import java.time.ZoneOffset;
import java.util.Set;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;

public final class TokenServiceTest {
    @TempDir
    Path state;

    @Test
    void rotatingAShortLivedTokenNeverExtendsTheOldToken() throws Exception {
        Instant now = Instant.parse("2026-12-26T00:00:00Z");
        Clock clock = Clock.fixed(now, ZoneOffset.UTC);
        TokenService tokens = new TokenService(state, "survival", clock);
        tokens.initialize("http://127.0.0.1:25580", 25580);
        AuthContext root = new AuthContext("root", Set.of("read", "control"), true, now);
        Instant expiry = now.plusSeconds(30);
        TokenService.IssuedToken issued = tokens.derive(root, "short-lived", Set.of("read"), expiry);
        String tokenId = (String) issued.tokenInfo().get("id");

        TokenService.RotatedToken rotated = tokens.rotate(root, tokenId, 300);
        // Grace is 300s but the old token only had 30s left: rotation must not extend it.
        assertFalse(rotated.previousTokenExpiresAt().isAfter(expiry));
        assertEquals(expiry, rotated.previousTokenExpiresAt());
        assertEquals(expiry, rotated.tokenInfo().get("expiresAt"));

        // A token without its own expiry still gets the full grace window.
        TokenService.IssuedToken durable = tokens.derive(root, "durable", Set.of("read"), null);
        TokenService.RotatedToken durableRotated = tokens.rotate(root, (String) durable.tokenInfo().get("id"), 300);
        assertEquals(now.plusSeconds(300), durableRotated.previousTokenExpiresAt());
    }
}
