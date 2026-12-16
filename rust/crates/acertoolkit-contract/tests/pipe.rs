//! The named pipe: who may use it, and a whole call over a real pipe.

mod common;

use std::io::BufReader;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use acertoolkit_contract::pipe::{Descriptor, PIPE_SDDL, PipeServer};
use common::{Scripted, receive, send};
use serde_json::json;

/// The same security descriptor as the C# service's `ToolkitPipe.Security()`, recorded in SDDL.
#[test]
fn the_pipe_has_the_csharp_services_owner_and_access_rules() {
    let recorded = std::fs::read_to_string(common::fixture_path(&["pipe", "security.sddl"])).unwrap();
    assert_eq!(PIPE_SDDL, recorded.trim());
    Descriptor::from_sddl(PIPE_SDDL).unwrap();
}

/// The service's access rules without its owner (a test isn't SYSTEM, and only SYSTEM can make LocalSystem the owner),
/// and full control for the owner, this test: users may not add pipe instances, which the server does for each client.
fn test_sddl() -> String {
    format!("{}(A;;0x1f019f;;;OW)", PIPE_SDDL.strip_prefix("O:SY").unwrap())
}

fn unique_name() -> String {
    let unique = SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos();
    format!("AcerToolkit.Tests.{}.{unique}", std::process::id())
}

fn open_client(name: &str) -> std::fs::File {
    let path = format!(r"\\.\pipe\{name}");
    for _ in 0..200 {
        if let Ok(file) = std::fs::OpenOptions::new().read(true).write(true).open(&path) {
            return file;
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    panic!("the pipe {path} never opened");
}

#[test]
fn a_client_calls_the_service_over_the_pipe() {
    let name = unique_name();
    let server = PipeServer::with_security(&name, &test_sddl()).unwrap();
    let service = Scripted::new();
    *service.answer.lock().unwrap() = json!(true);
    let running = {
        let server = server.clone();
        let service = service.clone();
        std::thread::spawn(move || server.run(service))
    };

    let mut client = open_client(&name);
    send(
        &mut client,
        &json!({"jsonrpc":"2.0","id":7,"method":"GetCoolBoostAsync","params":[]}),
    );
    let (_, answer) = receive(&mut BufReader::new(&client)).unwrap().unwrap();
    assert_eq!(answer, json!({"jsonrpc":"2.0","id":7,"result":true}));

    // A second server can't share the name: it was made as the first instance.
    let impostor = PipeServer::with_security(&name, &test_sddl()).unwrap();
    let refused = impostor.run(service.clone()).unwrap_err();
    assert_eq!(refused.kind(), std::io::ErrorKind::PermissionDenied);

    server.stop();
    running.join().unwrap().unwrap();
    // Stopping disconnected the client.
    assert!(receive(&mut BufReader::new(&client)).map_or(true, |m| m.is_none()));
}
