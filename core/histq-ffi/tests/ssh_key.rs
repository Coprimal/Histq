//! The op that makes a new SSH key, as `histq_core.h` describes it.

mod host;
#[cfg(unix)]
#[path = "../../histq-core/tests/script/mod.rs"]
mod script;

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use host::{TempFolder, run};

fn generate(program: &Value, path: &Path, comment: &str) -> Result<Value, Value> {
    let rules = if cfg!(windows) { "windows" } else { "posix" };
    let request = json!({"ssh_key.generate": {
        "program": program, "env": {"PATH": "/usr/bin:/bin"}, "stop_mode": "kill_tree", "path": path,
        "path_rules": rules, "comment": comment, "refuse_link_folder": true,
    }});
    let (kind, reply) = run(&request).end();
    let reply = serde_json::from_str(&reply).unwrap();
    if kind == 1 { Ok(reply) } else { Err(reply) }
}

fn error(kind: &str) -> Result<Value, Value> {
    Err(json!({"kind": kind, "fields": {}}))
}

fn link_folder(target: &Path, link: &Path) {
    #[cfg(unix)]
    std::os::unix::fs::symlink(target, link).unwrap();
    #[cfg(windows)]
    {
        let junction = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .args([link, target])
            .output();
        assert!(junction.unwrap().status.success());
    }
}

#[test]
fn nothing_that_is_there_is_replaced() {
    let folder = TempFolder::new("ssh-key-refusals");
    let at = |name: &str| folder.0.join(name);
    let exists = |path: &Path| Err(json!({"kind": "key_exists", "fields": {"path": path}}));
    fs::write(at("private"), "old").unwrap();
    fs::write(at("public.pub"), "old").unwrap();
    fs::create_dir(at("folder")).unwrap();
    link_folder(&at("folder"), &at("link"));
    // Where nothing stands in the way, the last check says that there is no program.
    let missing = &json!(null);
    assert_eq!(
        generate(missing, &at("private"), "me"),
        exists(&at("private"))
    );
    assert_eq!(
        generate(missing, &at("public"), "me"),
        exists(&at("public.pub"))
    );
    assert_eq!(
        generate(missing, &at("folder"), "me"),
        exists(&at("folder"))
    );
    #[cfg(unix)]
    {
        std::os::unix::fs::symlink(at("gone"), at("dangling")).unwrap();
        assert_eq!(
            generate(missing, &at("dangling"), "me"),
            exists(&at("dangling"))
        );
    }
    assert_eq!(
        generate(missing, &at("new"), "me"),
        error("program_missing")
    );
    // Any program: it does not run.
    let program = &json!(host::git_program());
    assert_eq!(
        generate(program, &at("link/new"), "me"),
        error("link_folder")
    );
    assert_eq!(fs::read_to_string(at("private")).unwrap(), "old");
    assert_eq!(fs::read_dir(at("folder")).unwrap().count(), 0);

    for comment in [
        "-N",
        "a\nssh-ed25519 AAAA evil",
        "a\0b",
        "a\u{7f}",
        "a\u{85}",
    ] {
        assert_eq!(
            generate(program, &at("new"), comment),
            error("invalid_comment"),
            "{comment:?}"
        );
    }
    for name in ["-f", "a\nb", "folder/"] {
        assert_eq!(
            generate(program, &at(name), ""),
            error("invalid_path"),
            "{name:?}"
        );
    }
    assert_eq!(
        generate(program, Path::new("new"), ""),
        error("invalid_path")
    );
    #[cfg(windows)]
    for path in [r"\\localhost\share\new", r"\\?\C:\new", r"C:new"] {
        assert_eq!(
            generate(program, Path::new(path), ""),
            error("invalid_path"),
            "{path}"
        );
    }
}

#[cfg(unix)]
#[test]
fn the_program_runs_in_a_folder_for_the_user_alone() {
    use std::os::unix::fs::PermissionsExt;

    let folder = TempFolder::new("ssh-key-new");
    let program = folder.0.join("keygen");
    // It has no stdin, so it never gets a "yes".
    script::write(
        &program,
        r#"pwd -P > "$6"; for a; do echo "[$a]" >> "$6"; done; cat >> "$6"; echo no >&2; exit 1"#,
    );
    let path = folder.0.join("new/inner/key");
    let result = generate(&json!(program), &path, "Ada's key");
    assert_eq!(result, Ok(json!({"exit_code": 1, "stderr_tail": "no\n"})));
    let folder = path.parent().unwrap();
    let real = folder.canonicalize().unwrap();
    let (real, shown) = (real.display(), path.display());
    let expected =
        format!("{real}\n[-t]\n[ed25519]\n[-C]\n[Ada's key]\n[-f]\n[{shown}]\n[-N]\n[]\n");
    assert_eq!(fs::read_to_string(&path).unwrap(), expected);
    for folder in [folder, folder.parent().unwrap()] {
        assert_eq!(
            folder.metadata().unwrap().permissions().mode() & 0o777,
            0o700
        );
    }
}
