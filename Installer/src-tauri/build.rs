fn main() {
    // 前端资源是在 generate_context! 里嵌入可执行文件的，而 cargo 不会跟踪 ../dist 的变化：
    // 只改 dist 下的 html/css/js 时不会重新编译，安装器会继续用旧界面。
    // 这里显式声明依赖，改完前端直接 cargo build / tauri dev 即可生效。
    println!("cargo:rerun-if-changed=../dist");
    tauri_build::build()
}
