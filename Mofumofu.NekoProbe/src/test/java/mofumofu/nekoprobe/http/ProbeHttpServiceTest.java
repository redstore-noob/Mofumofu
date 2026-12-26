package mofumofu.nekoprobe.http;

import mofumofu.nekoprobe.ProbeConfig;
import mofumofu.nekoprobe.api.ApiException;
import mofumofu.nekoprobe.api.Protocol;
import mofumofu.nekoprobe.backup.BackupService;
import mofumofu.nekoprobe.bukkit.ConsoleRing;
import mofumofu.nekoprobe.bukkit.EventService;
import mofumofu.nekoprobe.bukkit.OperationRegistry;
import mofumofu.nekoprobe.bukkit.ServerGateway;
import mofumofu.nekoprobe.files.PropertiesService;
import mofumofu.nekoprobe.files.SafeFileService;
import mofumofu.nekoprobe.security.AuditLog;
import mofumofu.nekoprobe.security.AuthContext;
import mofumofu.nekoprobe.security.ConfirmationService;
import mofumofu.nekoprobe.security.TokenRateLimiter;
import mofumofu.nekoprobe.security.TokenService;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.io.IOException;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Clock;
import java.time.Instant;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

public final class ProbeHttpServiceTest {
    @TempDir
    Path root;

    private Path state;
    private ExecutorService executor;
    private ProbeHttpService service;
    private String token;
    private int port;

    @BeforeEach
    void setUp() throws Exception {
        state = root.resolve("state");
        Files.createDirectories(state);
        port = freePort();
        Clock clock = Clock.systemUTC();
        ProbeConfig config = new ProbeConfig("survival", port, "", state, null);
        ConsoleRing journal = new ConsoleRing(256, clock);
        FakeGateway gateway = new FakeGateway();
        TokenService tokens = new TokenService(state, "survival", clock);
        tokens.initialize(null, port);
        token = tokens.derive(new AuthContext("root", Set.of("read"), true, clock.instant()),
                "http-test", Set.of("read"), null).token();
        ProbeRouter router = new ProbeRouter(config, "test", clock, System.nanoTime(), tokens,
                new TokenRateLimiter(1000, clock), new AuditLog(state, clock), new ConfirmationService("survival", clock),
                gateway, new SafeFileService(root, state), new PropertiesService(root),
                new BackupService(root, state, clock, gateway), new OperationRegistry(clock, journal),
                journal, new EventService(clock, journal, null));
        executor = Executors.newFixedThreadPool(4);
        service = new ProbeHttpService(config, router, tokens, journal, clock, executor, message -> {
        });
        service.start();
    }

    @AfterEach
    void tearDown() {
        if (service != null) {
            service.stop();
        }
        if (executor != null) {
            executor.shutdownNow();
        }
    }

    @Test
    void declaredOversizedBodyIsRejectedWithPayloadTooLarge() throws Exception {
        HttpClient client = HttpClient.newBuilder().version(HttpClient.Version.HTTP_1_1).build();
        byte[] payload = new byte[Protocol.MAX_BODY_BYTES + 1024];
        Arrays.fill(payload, (byte) 'a');
        HttpRequest request = HttpRequest.newBuilder(URI.create("http://127.0.0.1:" + port + "/v1/servers/survival/handshake"))
                .header("Authorization", "Bearer " + token)
                .header("Content-Type", "application/json")
                .POST(HttpRequest.BodyPublishers.ofByteArray(payload))
                .build();
        HttpResponse<String> response = client.send(request, HttpResponse.BodyHandlers.ofString());
        assertEquals(413, response.statusCode(), response.body());
        assertTrue(response.body().contains("\"code\":\"payload_too_large\""), response.body());
    }

    @Test
    void oversizedStreamingBodyIsClassifiedAsPayloadTooLarge() {
        // Streamed (chunked) bodies trip Undertow's MAX_ENTITY_SIZE while the handler is reading,
        // which surfaces as a RequestTooBigException (an IOException) rather than the declared
        // Content-Length pre-check.
        ApiException error = ProbeHttpService.classifyFailure(
                new io.undertow.server.RequestTooBigException("UT000020: Connection terminated as request was larger than 2228224"));
        assertNotNull(error);
        assertEquals(413, error.status());
        assertEquals("payload_too_large", error.code());
    }

    @Test
    void otherBodyReadFailuresStayBadRequest() {
        ApiException error = ProbeHttpService.classifyFailure(new IOException("connection closed"));
        assertNotNull(error);
        assertEquals(400, error.status());
        assertEquals("invalid_request", error.code());
    }

    private static int freePort() throws IOException {
        try (ServerSocket socket = new ServerSocket(0, 0, InetAddress.getLoopbackAddress())) {
            return socket.getLocalPort();
        }
    }

    private static final class FakeGateway implements ServerGateway {
        @Override
        public Map<String, Object> status() {
            return Map.of("state", "running", "onlinePlayers", 0, "maxPlayers", 20);
        }

        @Override
        public Map<String, Object> serverInfo() {
            return Map.of("serverName", "Test", "serverImplementationVersion", "Paper test",
                    "minecraftVersion", "1.21.4");
        }

        @Override
        public Map<String, Object> onlinePlayers() {
            return Map.of("onlineCount", 0, "maxPlayers", 20, "players", List.of());
        }

        @Override
        public boolean dispatchCommand(String command) {
            return true;
        }

        @Override
        public Map<String, Object> playerList(String kind) {
            return Map.of("kind", kind, "revision", "r1", "entries", List.of());
        }

        @Override
        public Map<String, Object> addPlayer(String kind, String playerName, String expectedRevision,
                                             Integer opLevel, Boolean bypassesPlayerLimit, String reason,
                                             Instant expiresAt) {
            return Map.of("kind", kind, "revision", "r2", "entry", Map.of("name", playerName), "removed", false);
        }

        @Override
        public Map<String, Object> removePlayer(String kind, String playerName, String expectedRevision) {
            return Map.of("kind", kind, "revision", "r2", "entry", Map.of("name", playerName), "removed", true);
        }

        @Override
        public void saveOff() {
        }

        @Override
        public void saveAllFlush() {
        }

        @Override
        public void saveOn() {
        }
    }
}
