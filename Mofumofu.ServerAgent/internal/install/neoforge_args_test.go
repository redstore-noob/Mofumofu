// Copyright 2026 Mofumofu
// SPDX-License-Identifier: Apache-2.0

package install

import (
	"os"
	"runtime"
	"strings"
	"testing"
)

func TestNeoForgeArgsName(t *testing.T) {
	cases := []struct {
		goos string
		want string
	}{
		{"windows", neoforgeWinArgs},
		{"linux", neoforgeUnixArgs},
		{"darwin", neoforgeUnixArgs},
	}
	for _, tc := range cases {
		if got := neoforgeArgsName(tc.goos); got != tc.want {
			t.Errorf("neoforgeArgsName(%q) = %q, want %q", tc.goos, got, tc.want)
		}
	}
}

func TestNeoForgeArgsCandidatesPrefersPlatform(t *testing.T) {
	for _, goos := range []string{"windows", "linux", "darwin"} {
		got := neoforgeArgsCandidates(goos)
		if len(got) != 2 {
			t.Fatalf("neoforgeArgsCandidates(%q) 返回 %d 项，want 2", goos, len(got))
		}
		if want := neoforgeArgsName(goos); got[0] != want {
			t.Errorf("neoforgeArgsCandidates(%q)[0] = %q, want %q", goos, got[0], want)
		}
		if got[0] == got[1] {
			t.Errorf("neoforgeArgsCandidates(%q) 的首选与回退相同：%q", goos, got[0])
		}
	}
}

// 安装流程记录的参数文件和启动脚本引用的文件名必须一致。
func TestWriteStartScriptUsesPlatformArgsFile(t *testing.T) {
	directory := t.TempDir()
	path, err := WriteStartScript(directory, CoreNeoForge, "21.4.156", "", "/usr/bin/java")
	if err != nil {
		t.Fatalf("WriteStartScript: %v", err)
	}
	content, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("read start script: %v", err)
	}
	script := string(content)

	want := neoforgeArgsName(runtime.GOOS)
	if !strings.Contains(script, want) {
		t.Errorf("启动脚本缺少 %q：\n%s", want, script)
	}
	other := neoforgeArgsCandidates(runtime.GOOS)[1]
	if strings.Contains(script, other) {
		t.Errorf("启动脚本引用了非本平台参数文件 %q：\n%s", other, script)
	}
}
