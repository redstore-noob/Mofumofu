// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Mofumofu

package protocol_test

import (
	"encoding/json"
	"math"
	"os"
	"path/filepath"
	"reflect"
	"testing"
	"time"

	"github.com/redstore-noob/Mofumofu/agent-go/internal/protocol"
)

// round3Golden was generated from the C# Mofumofu.RemoteProtocol DTOs with
// ProtocolJson.Serialize by artifacts/agent-protocol-go-audit/ContractGolden.
// It is the cross-language wire contract: every vector must be reproducible by
// the Go Agent's protocol.Marshal byte-for-byte (except vectors explicitly
// marked byteExact=false, which only differ in map key order).
type round3Golden struct {
	Name      string `json:"name"`
	JSON      string `json:"json"`
	ByteExact bool   `json:"byteExact"`
}

func TestRound3CrossLanguageContractVectors(t *testing.T) {
	payload, err := os.ReadFile(filepath.Join("testdata", "round3-contract-golden.json"))
	if err != nil {
		t.Fatalf("read golden: %v", err)
	}
	var golden []round3Golden
	if err := json.Unmarshal(payload, &golden); err != nil {
		t.Fatalf("decode golden: %v", err)
	}
	vectors := round3ContractVectors(t)
	if len(golden) != len(vectors) {
		t.Fatalf("vector count = %d, golden = %d", len(vectors), len(golden))
	}
	for _, vector := range golden {
		value, ok := vectors[vector.Name]
		if !ok {
			t.Errorf("missing Go vector for %q", vector.Name)
			continue
		}
		t.Run(vector.Name, func(t *testing.T) {
			encoded, err := protocol.Marshal(value)
			if err != nil {
				t.Fatalf("Marshal() error = %v", err)
			}
			if vector.ByteExact {
				if string(encoded) != vector.JSON {
					t.Fatalf("Marshal() = %s\nC# golden = %s", encoded, vector.JSON)
				}
			} else if !jsonEqual(t, encoded, []byte(vector.JSON)) {
				t.Fatalf("JSON differs from C# golden:\nGo        = %s\nC# golden = %s", encoded, vector.JSON)
			}
			if _, ok := value.(protocol.WebSocketFrame); ok {
				var decoded protocol.WebSocketFrame
				if err := protocol.Unmarshal([]byte(vector.JSON), &decoded); err != nil {
					t.Fatalf("Unmarshal(C# golden) error = %v", err)
				}
				reencoded, err := protocol.Marshal(decoded)
				if err != nil {
					t.Fatalf("Marshal(decoded) error = %v", err)
				}
				if string(reencoded) != vector.JSON {
					t.Fatalf("frame round-trip = %s, want %s", reencoded, vector.JSON)
				}
			}
		})
	}
}

func jsonEqual(t *testing.T, left, right []byte) bool {
	t.Helper()
	var leftValue, rightValue any
	if err := json.Unmarshal(left, &leftValue); err != nil {
		t.Fatalf("decode left: %v", err)
	}
	if err := json.Unmarshal(right, &rightValue); err != nil {
		t.Fatalf("decode right: %v", err)
	}
	return reflect.DeepEqual(leftValue, rightValue)
}

func round3ContractVectors(t *testing.T) map[string]any {
	t.Helper()
	utc := time.Date(2026, 11, 22, 8, 0, 0, 0, time.UTC)
	fractional := time.Date(2026, 11, 22, 8, 0, 0, 123456700, time.UTC)
	trailingZero := time.Date(2026, 11, 22, 8, 0, 0, 120000000, time.UTC)
	offsetTime := time.Date(2026, 11, 22, 16, 30, 45, 765432100, time.FixedZone("", 8*3600))
	negativeOffset := time.Date(2026, 1, 2, 3, 4, 5, 0, time.FixedZone("", -(5*3600+30*60)))
	utcTimestamp := protocol.NewTimestamp(utc)
	sampleUUID, err := protocol.ParseUUID("00112233-4455-6677-8899-aabbccddeeff")
	if err != nil {
		t.Fatalf("ParseUUID: %v", err)
	}
	ptrTimestamp := func(value time.Time) *protocol.Timestamp {
		timestamp := protocol.NewTimestamp(value)
		return &timestamp
	}

	operationInfo := protocol.OperationInfo{
		ID:        "op-1",
		Kind:      "backup.create",
		State:     ptr(protocol.OperationStateRunning),
		CreatedAt: utcTimestamp,
		StartedAt: ptrTimestamp(fractional),
		CompletedAt: func() *protocol.Timestamp {
			value := utcTimestamp
			return &value
		}(),
		ProgressPercent: ptr(42.5),
		Message:         ptr("working"),
		Metadata:        map[string]string{"backupId": "backup.zip"},
		Error:           &protocol.APIError{Code: protocol.CodeOperationFailed, Message: "failed"},
	}

	vectors := map[string]any{
		"handshakeRequest": protocol.HandshakeRequest{
			ClientName:            "Mofumofu.Launcher",
			ClientVersion:         "1.2.3",
			RequestedCapabilities: []string{"read", "files", "future.capability"},
		},
		"handshakeResponse": protocol.HandshakeResponse{
			InstanceID:                  "survival",
			ServerName:                  "Survival <Server>",
			DeploymentMode:              protocol.DeploymentModeAgent,
			ServerImplementationVersion: "agent-1.0.0",
			Capabilities:                []string{protocol.CapabilityRead, protocol.CapabilityConsole, "future.capability"},
			Scopes:                      []string{protocol.ScopeRead, protocol.ScopeFiles},
			ServerTime:                  utcTimestamp,
			WebSocketPath:               ptr(protocol.WebSocketPath),
			TokenID:                     ptr("tok_1"),
		},
		"statusResponse": protocol.StatusResponse{
			InstanceID:       "survival",
			State:            ptr(protocol.ServerStateRunning),
			OnlinePlayers:    2,
			MaxPlayers:       20,
			CPUPercent:       ptr(12.5),
			MemoryUsedBytes:  ptr(int64(536870912)),
			MemoryMaxBytes:   ptr(int64(1073741824)),
			TPS:              ptr(20.0),
			UptimeSeconds:    ptr(int64(3600)),
			MinecraftVersion: ptr("1.21.1"),
			MOTD:             ptr("A Mofumofu server"),
			ObservedAt:       utcTimestamp,
		},
		"apiError": protocol.APIError{
			Code:        protocol.CodeRevisionConflict,
			Message:     "The resource revision does not match.",
			Details:     map[string]string{"expectedRevision": "r1", "path": "server.properties"},
			RequestID:   ptr("req-1"),
			OperationID: ptr("op-1"),
		},
		"apiErrorInvalidVersion":     *protocol.CreateInvalidAPIVersion(ptr("bad")),
		"apiErrorInvalidVersionNull": *protocol.CreateInvalidAPIVersion(nil),
		"apiErrorUnsupportedVersion": *protocol.CreateUnsupportedAPIVersion("2.3"),
		"operationInfo":              operationInfo,
		"operationResponse": protocol.OperationResponse{Operation: protocol.OperationInfo{
			ID:    "op-2",
			Kind:  "file.delete",
			State: ptr(protocol.OperationStateSucceeded),
		}},
		"confirmationPrepareResponse": protocol.ConfirmationPrepareResponse{
			ConfirmationID:   "cfm-1",
			Action:           protocol.ConfirmationActionControlStart,
			Summary:          "Confirm server start",
			CreatedAt:        utcTimestamp,
			ExpiresAt:        protocol.NewTimestamp(utc.Add(60 * time.Second)),
			ExpiresInSeconds: ptr(60),
		},
		"confirmationExecuteRequest": protocol.ConfirmationExecuteRequest{ConfirmationID: "cfm-1"},
		"confirmationExecuteResponse": protocol.ConfirmationExecuteResponse{Operation: protocol.OperationInfo{
			ID:        "op-1",
			Kind:      "control.start",
			State:     ptr(protocol.OperationStateQueued),
			CreatedAt: utcTimestamp,
		}},
		"serverEvent": protocol.ServerEvent{
			EventID:    "evt_1",
			Type:       protocol.EventTypeServerStateChanged,
			OccurredAt: utcTimestamp,
			Message:    "Server state changed from offline to running.",
			Details:    map[string]string{"current": "running", "previous": "offline"},
		},
		"consoleCommandRequest":  protocol.ConsoleCommandRequest{Command: "say hello"},
		"consoleCommandResponse": protocol.ConsoleCommandResponse{Accepted: true, SentAt: utcTimestamp, OperationID: ptr("op-3")},
		"consoleEntry": protocol.ConsoleEntry{
			Sequence: 7, Timestamp: utcTimestamp, Level: "INFO", Source: "minecraft", Message: "Done (1.234s)!",
		},
		"onlinePlayersResponse": protocol.OnlinePlayersResponse{
			OnlineCount: 1,
			MaxPlayers:  20,
			ObservedAt:  utcTimestamp,
			Players: []protocol.PlayerInfo{{
				Name: "Steve", UUID: &sampleUUID, JoinedAt: ptrTimestamp(utc),
				OnlineSeconds: ptr(int64(120)), PingMilliseconds: ptr(15), GameMode: ptr("survival"),
			}},
		},
		"playerListResponse": protocol.PlayerListResponse{
			Kind:     protocol.PlayerListOps,
			Revision: "pl_abc",
			Entries: []protocol.PlayerListEntry{{
				Name: "Steve", UUID: &sampleUUID, OpLevel: ptr(4), BypassesPlayerLimit: ptr(false),
				Reason: ptr("r"), Source: ptr("s"), CreatedAt: ptrTimestamp(utc), ExpiresAt: ptrTimestamp(utc),
			}},
		},
		"playerAddRequest": protocol.PlayerAddRequest{
			PlayerName: "Steve", ExpectedRevision: ptr("pl_abc"), OpLevel: ptr(2),
			BypassesPlayerLimit: ptr(true), Reason: ptr("trusted"), ExpiresAt: ptrTimestamp(utc),
		},
		"playerRemoveRequest": protocol.PlayerRemoveRequest{PlayerName: "Steve", ExpectedRevision: ptr("pl_abc")},
		"playerMutationResponse": protocol.PlayerMutationResponse{
			Kind:     protocol.PlayerListWhitelist,
			Revision: "pl_def",
			Entry:    protocol.PlayerListEntry{Name: "Alex", UUID: &sampleUUID},
			Removed:  true,
		},
		"fileListResponse": protocol.FileListResponse{
			Path: "config",
			Entries: []protocol.FileEntry{
				{Path: "config", IsDirectory: true, Writable: true},
				{Path: "config/server.properties", IsDirectory: false, SizeBytes: ptr(int64(1234)), ModifiedAt: ptrTimestamp(utc), Revision: ptr("r_1"), Writable: true},
			},
		},
		"fileContentResponse": protocol.FileContentResponse{
			Path: "config/server.properties", Content: "motd=Hello\n", Encoding: ptr("utf-8"),
			Revision: "r_1", SizeBytes: 11, ModifiedAt: ptrTimestamp(utc),
		},
		"fileWriteRequest": protocol.FileWriteRequest{Path: "config/server.properties", Content: "motd=Hi\n", ExpectedRevision: "r_1"},
		"fileWriteResponse": protocol.FileWriteResponse{
			Path: "config/server.properties", Revision: "r_2", SizeBytes: 8, ModifiedAt: utcTimestamp,
		},
		"fileCreateRequest": protocol.FileCreateRequest{Path: "config/new.txt", IsDirectory: true},
		"fileRenameRequest": protocol.FileRenameRequest{Path: "config/old.txt", NewName: "new.txt", ExpectedRevision: "r_2"},
		"fileMutationResponse": protocol.FileMutationResponse{
			Path: "config/new.txt", Revision: "r_3", IsDirectory: false, ModifiedAt: utcTimestamp,
		},
		"fileDeleteRequest": protocol.FileDeleteRequest{Path: "config/new.txt", ExpectedRevision: "r_3"},
		"serverPropertiesResponse": protocol.ServerPropertiesResponse{
			Revision: "p_1", RestartRequired: false,
			Properties: map[string]string{"max-players": "20", "motd": "Hello"},
		},
		"serverPropertiesPatchRequest": protocol.ServerPropertiesPatchRequest{
			ExpectedRevision: "p_1",
			Changes:          map[string]*string{"max-players": ptr("30"), "motd": nil},
		},
		"serverPropertiesPatchResponse": protocol.ServerPropertiesPatchResponse{
			Revision: "p_2", RestartRequired: ptr(true), AppliedAt: utcTimestamp,
			Properties: map[string]string{"max-players": "30"},
		},
		"backupListResponse": protocol.BackupListResponse{
			Backups: []protocol.BackupMetadata{{
				ID: "cold-20261122-080000.zip", Label: "Before upgrade", Description: ptr("Manual backup"),
				CreatedAt: utcTimestamp, SizeBytes: 2048,
				SHA256:           "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
				MinecraftVersion: ptr("1.21.1"),
			}},
		},
		"backupCreateRequest": protocol.BackupCreateRequest{Label: "Manual", Description: ptr("Before upgrade")},
		"backupCreateResponse": protocol.BackupCreateResponse{
			Backup: protocol.BackupMetadata{
				ID: "hot-20261122-080000.zip", Label: "hot", CreatedAt: utcTimestamp, SizeBytes: 10, SHA256: "aa",
			},
			Operation: protocol.OperationInfo{ID: "op-4", Kind: "backup.create", State: ptr(protocol.OperationStateSucceeded), CreatedAt: utcTimestamp},
		},
		"backupRestoreRequest": protocol.BackupRestoreRequest{BackupID: "cold-20261122-080000.zip"},
		"backupDeleteRequest":  protocol.BackupDeleteRequest{BackupID: "cold-20261122-080000.zip"},
		"controlRequest":       protocol.ControlRequest{Action: protocol.ControlActionRestart},
		"controlResponse": protocol.ControlResponse{
			Action: protocol.ControlActionRestart,
			Operation: protocol.OperationInfo{
				ID: "op-5", Kind: "control.restart", State: ptr(protocol.OperationStateQueued), CreatedAt: utcTimestamp,
			},
		},
		"tokenInfo": protocol.TokenInfo{
			ID: "tok_1", Name: "launcher", IsRoot: false, Scopes: []string{protocol.ScopeRead, protocol.ScopeFiles},
			CreatedAt: utcTimestamp, ExpiresAt: ptrTimestamp(utc),
		},
		"tokenListResponse": protocol.TokenListResponse{
			Tokens: []protocol.TokenInfo{{
				ID: "tok_1", Name: "root", IsRoot: true, Scopes: []string{protocol.ScopeRead}, CreatedAt: utcTimestamp,
			}},
		},
		"tokenDeriveRequest": protocol.TokenDeriveRequest{
			Name: "child", Scopes: []string{protocol.ScopeRead, protocol.ScopeCommand}, ExpiresAt: ptrTimestamp(utc),
		},
		"tokenIssuedResponse": protocol.TokenIssuedResponse{
			Token: repeat('a', protocol.TokenHexLength),
			TokenInfo: protocol.TokenInfo{
				ID: "tok_2", Name: "child", Scopes: []string{protocol.ScopeRead}, CreatedAt: utcTimestamp,
			},
		},
		"tokenRevokeRequest":  protocol.TokenRevokeRequest{TokenID: "tok_2"},
		"tokenRevokeResponse": protocol.TokenRevokeResponse{TokenID: "tok_2", RevokedAt: utcTimestamp},
		"tokenRotateRequest":  protocol.TokenRotateRequest{TokenID: "tok_2", GracePeriodSeconds: ptr(600)},
		"tokenRotateResponse": protocol.TokenRotateResponse{
			Token: repeat('b', protocol.TokenHexLength),
			TokenInfo: protocol.TokenInfo{
				ID: "tok_2", Name: "child", Scopes: []string{protocol.ScopeRead}, CreatedAt: utcTimestamp,
			},
			PreviousTokenExpiresAt: protocol.NewTimestamp(utc.Add(600 * time.Second)),
		},
		"tokenRotateRequestDefaultGrace": protocol.TokenRotateRequest{TokenID: "tok_2"},

		"statusZero":                         protocol.StatusResponse{},
		"operationResponseZero":              protocol.OperationResponse{},
		"apiErrorZero":                       protocol.APIError{},
		"resetFrameZero":                     protocol.ResetFrame{},
		"fileContentResponseDefaultEncoding": protocol.FileContentResponse{Encoding: ptr("")},
		"propertiesPatchRequestEmpty":        protocol.ServerPropertiesPatchRequest{ExpectedRevision: "r1", Changes: map[string]*string{}},

		"timestampFractional":     protocol.StatusResponse{ObservedAt: protocol.NewTimestamp(fractional)},
		"timestampTrailingZero":   protocol.StatusResponse{ObservedAt: protocol.NewTimestamp(trailingZero)},
		"timestampOffset":         protocol.StatusResponse{ObservedAt: protocol.NewTimestamp(offsetTime)},
		"timestampNegativeOffset": protocol.StatusResponse{ObservedAt: protocol.NewTimestamp(negativeOffset)},

		"escaping": protocol.APIError{
			Message: "<>&'\"+`\\\b\f\n\r\t\x00\u00e9\u2028\u2029\U0001F600\u4e16\u754c\x7f",
		},

		"double0_1":       protocol.OperationInfo{ProgressPercent: ptr(0.1), CreatedAt: utcTimestamp},
		"double1e_7":      protocol.OperationInfo{ProgressPercent: ptr(1e-7), CreatedAt: utcTimestamp},
		"double1e20":      protocol.OperationInfo{ProgressPercent: ptr(1e20), CreatedAt: utcTimestamp},
		"doubleNegative":  protocol.OperationInfo{ProgressPercent: ptr(-0.25), CreatedAt: utcTimestamp},
		"doubleIntegral":  protocol.OperationInfo{ProgressPercent: ptr(100.0), CreatedAt: utcTimestamp},
		"d1e_4":           protocol.OperationInfo{ProgressPercent: ptr(0.0001), CreatedAt: utcTimestamp},
		"d1e_5":           protocol.OperationInfo{ProgressPercent: ptr(0.00001), CreatedAt: utcTimestamp},
		"d1e_6":           protocol.OperationInfo{ProgressPercent: ptr(0.000001), CreatedAt: utcTimestamp},
		"d1e14":           protocol.OperationInfo{ProgressPercent: ptr(1e14), CreatedAt: utcTimestamp},
		"d1e15":           protocol.OperationInfo{ProgressPercent: ptr(1e15), CreatedAt: utcTimestamp},
		"d1e16":           protocol.OperationInfo{ProgressPercent: ptr(1e16), CreatedAt: utcTimestamp},
		"d1e17":           protocol.OperationInfo{ProgressPercent: ptr(1e17), CreatedAt: utcTimestamp},
		"d1e21":           protocol.OperationInfo{ProgressPercent: ptr(1e21), CreatedAt: utcTimestamp},
		"dSubnormal":      protocol.OperationInfo{ProgressPercent: ptr(1e-323), CreatedAt: utcTimestamp},
		"dMaxValue":       protocol.OperationInfo{ProgressPercent: ptr(1.7976931348623157e308), CreatedAt: utcTimestamp},
		"dEpsilon":        protocol.OperationInfo{ProgressPercent: ptr(5e-324), CreatedAt: utcTimestamp},
		"dLongFraction":   protocol.OperationInfo{ProgressPercent: ptr(1.2345678901234567), CreatedAt: utcTimestamp},
		"dPointThreePlus": protocol.OperationInfo{ProgressPercent: ptr(0.30000000000000004), CreatedAt: utcTimestamp},
		"dLargeInteger":   protocol.OperationInfo{ProgressPercent: ptr(1234567890123456.0), CreatedAt: utcTimestamp},
		"dSmallFraction":  protocol.OperationInfo{ProgressPercent: ptr(123.456), CreatedAt: utcTimestamp},
		"dNegativeZero":   protocol.OperationInfo{ProgressPercent: ptr(negZero()), CreatedAt: utcTimestamp},
		"d1_5e_4":         protocol.OperationInfo{ProgressPercent: ptr(0.00015), CreatedAt: utcTimestamp},
		"d1_5e_5":         protocol.OperationInfo{ProgressPercent: ptr(0.000015), CreatedAt: utcTimestamp},
		"d1_5e16":         protocol.OperationInfo{ProgressPercent: ptr(1.5e16), CreatedAt: utcTimestamp},
		"d1_5e17":         protocol.OperationInfo{ProgressPercent: ptr(1.5e17), CreatedAt: utcTimestamp},
		"dNeg1e_5":        protocol.OperationInfo{ProgressPercent: ptr(-1e-5), CreatedAt: utcTimestamp},
		"dNeg1e17":        protocol.OperationInfo{ProgressPercent: ptr(-1e17), CreatedAt: utcTimestamp},

		"frameConsole": protocol.WebSocketFrame(protocol.ConsoleFrame{
			Cursor:  "18",
			SentAt:  utcTimestamp,
			Entries: []protocol.ConsoleEntry{{Sequence: 18, Timestamp: utcTimestamp, Level: "INFO", Source: "minecraft", Message: "hello"}},
		}),
		"frameEvent": protocol.WebSocketFrame(protocol.EventFrame{
			Cursor: "19",
			SentAt: utcTimestamp,
			Event: protocol.ServerEvent{
				EventID: "evt_1", Type: protocol.EventTypePlayerJoined, OccurredAt: utcTimestamp, Message: "Steve joined",
				Details: map[string]string{},
			},
		}),
		"frameSnapshot": protocol.WebSocketFrame(protocol.SnapshotFrame{
			Cursor:  "20",
			SentAt:  utcTimestamp,
			Status:  protocol.StatusResponse{InstanceID: "survival", State: ptr(protocol.ServerStateRunning), ObservedAt: utcTimestamp},
			Players: []protocol.PlayerInfo{{Name: "Steve"}},
			RecentConsole: []protocol.ConsoleEntry{{
				Sequence: 1, Timestamp: utcTimestamp, Level: "INFO", Source: "minecraft", Message: "line",
			}},
			ActiveOperations: []protocol.OperationInfo{{ID: "op-1", Kind: "backup.create", CreatedAt: utcTimestamp}},
		}),
		"frameReset": protocol.WebSocketFrame(protocol.ResetFrame{Cursor: "21", SentAt: utcTimestamp, Reason: "cache_overflow"}),
		"frameOperation": protocol.WebSocketFrame(protocol.OperationFrame{
			Cursor: "22",
			SentAt: utcTimestamp,
			Operation: protocol.OperationInfo{
				ID: "op-1", Kind: "backup.create", State: ptr(protocol.OperationStateFailed), CreatedAt: utcTimestamp,
			},
		}),

		"mapOrderNonSorted": protocol.ServerEvent{
			EventID:    "evt_map",
			Type:       "x",
			OccurredAt: utcTimestamp,
			Message:    "m",
			Details:    map[string]string{"zeta": "1", "alpha": "2", "mid": "3"},
		},
	}
	return vectors
}

func ptr[T any](value T) *T {
	return protocol.Ptr(value)
}

func repeat(character byte, count int) string {
	buffer := make([]byte, count)
	for index := range buffer {
		buffer[index] = character
	}
	return string(buffer)
}

func negZero() float64 {
	return math.Copysign(0, -1)
}
