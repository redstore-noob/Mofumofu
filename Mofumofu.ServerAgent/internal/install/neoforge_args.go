// Copyright 2026 Mofumofu
// SPDX-License-Identifier: Apache-2.0

package install

// NeoForge 安装器在大多数平台上会同时生成 win_args.txt 和 unix_args.txt。
// 安装流程记录的参数文件必须与启动脚本引用的文件名一致，否则 Linux 上会
// 引用到 Windows 的参数文件，服务器直接起不来。
//
// 这两处曾经各自按平台判断，容易漂移；现在统一走本文件的函数。

const (
	neoforgeWinArgs  = "win_args.txt"
	neoforgeUnixArgs = "unix_args.txt"
)

// neoforgeArgsName 返回指定平台应当使用的 NeoForge 参数文件名。
func neoforgeArgsName(goos string) string {
	if goos == "windows" {
		return neoforgeWinArgs
	}
	return neoforgeUnixArgs
}

// neoforgeArgsCandidates 返回按优先级排列的候选文件名：当前平台优先，
// 另一个作为回退（安装器可能只生成其中一份）。
func neoforgeArgsCandidates(goos string) []string {
	if neoforgeArgsName(goos) == neoforgeWinArgs {
		return []string{neoforgeWinArgs, neoforgeUnixArgs}
	}
	return []string{neoforgeUnixArgs, neoforgeWinArgs}
}
