package mofumofu.nekoprobe.security;

import com.fasterxml.jackson.annotation.JsonInclude;

import java.time.Instant;
import java.util.ArrayList;
import java.util.List;

final class TokenRegistry {
    private TokenRegistry() {
    }

    record Data(int schemaVersion, String instanceId, int generation, String linkSecret, List<Entry> tokens) {
        Data copy() {
            return new Data(schemaVersion, instanceId, generation, linkSecret,
                    tokens.stream().map(Entry::copy).toList());
        }
    }

    record Entry(
            String tokenId,
            String hash,
            List<String> scopes,
            Instant createdAt,
            @JsonInclude(JsonInclude.Include.ALWAYS) Instant notAfter,
            boolean revoked,
            boolean root,
            String name,
            Instant revokedAt) {
        Entry copy() {
            return new Entry(tokenId, hash, List.copyOf(scopes), createdAt, notAfter, revoked, root, name, revokedAt);
        }

        Entry withExpiry(Instant newNotAfter) {
            return new Entry(tokenId, hash, List.copyOf(scopes), createdAt, newNotAfter, revoked, root, name, revokedAt);
        }

        Entry revokedAt(Instant at) {
            return new Entry(tokenId, hash, List.copyOf(scopes), createdAt, notAfter, true, root, name, at);
        }
    }

    static Data newData(String instanceId, String linkSecret) {
        return new Data(1, instanceId, 0, linkSecret, new ArrayList<>());
    }
}
