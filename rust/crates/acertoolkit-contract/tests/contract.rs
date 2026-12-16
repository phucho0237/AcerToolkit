//! The Rust service's end of the pipe against the C# service's, message for message: every call the app makes and
//! every event the service raises, as recorded from the C# service (`tests/fixtures/wire`, written by the C# tests'
//! `WireFixtureTests`). For each call, the app's request goes in as the app sent it; the answer that comes out must be
//! the C# service's, member for member, after going through the Rust types both ways: the arguments into them (and
//! back out, unchanged), the result out of them.

mod common;

use std::io::BufReader;
use std::sync::Arc;

use acertoolkit_contract::rpc::{self, METHODS, codes};
use acertoolkit_contract::service::{ToolkitEvent, ToolkitService};
use common::{Scripted, fixtures, receive, same, send};
use serde_json::Value;

/// A connection to `rpc::serve` over a pair of anonymous pipes.
struct Connection {
    to_service: std::io::PipeWriter,
    from_service: BufReader<std::io::PipeReader>,
    serving: std::thread::JoinHandle<std::io::Result<()>>,
}

impl Connection {
    fn open(service: Arc<dyn ToolkitService>) -> Self {
        let (service_reader, to_service) = std::io::pipe().unwrap();
        let (from_service, service_writer) = std::io::pipe().unwrap();
        let serving = std::thread::spawn(move || rpc::serve(service, service_reader, service_writer));
        Self {
            to_service,
            from_service: BufReader::new(from_service),
            serving,
        }
    }

    fn next(&mut self) -> (Vec<String>, Value) {
        receive(&mut self.from_service)
            .unwrap()
            .expect("a message from the service")
    }

    fn close(self) -> std::io::Result<()> {
        drop(self.to_service);
        self.serving.join().unwrap()
    }
}

fn body<'a>(message: &'a Value, part: &str) -> &'a Value {
    &message[part]["Body"]
}

fn headers(message: &Value, part: &str) -> Vec<String> {
    serde_json::from_value(message[part]["Headers"].clone()).unwrap()
}

#[test]
fn every_call_is_answered_as_the_csharp_service_answers_it() {
    let service = Scripted::new();
    let mut connection = Connection::open(service.clone());
    let mut failures = Vec::new();
    let calls: Vec<_> = fixtures("wire")
        .into_iter()
        .filter(|(name, _)| !name.starts_with("event-"))
        .collect();
    assert!(calls.len() >= 60, "fixtures missing: {}", calls.len());

    for (name, fixture) in &calls {
        let request = body(fixture, "Request");
        let expected = body(fixture, "Response");
        *service.answer.lock().unwrap() = expected.get("result").cloned().unwrap_or(Value::Null);
        service.calls.lock().unwrap().clear();

        send(&mut connection.to_service, request);
        let (names, answer) = connection.next();
        if names != headers(fixture, "Response") {
            failures.push(format!("{name}: headers {names:?}"));
        }

        if let Some(error) = expected.get("error") {
            // The same error: its code, and for an unknown method its message. StreamJsonRpc's long messages about
            // arguments (and their .NET stack traces) are matched by their start.
            let code = error["code"].as_i64().unwrap();
            let message = error["message"].as_str().unwrap();
            let got = &answer["error"];
            let fits = answer["id"] == expected["id"]
                && got["code"].as_i64() == Some(code)
                && match code {
                    codes::METHOD_NOT_FOUND => got["message"].as_str() == Some(message),
                    _ => {
                        let start = &message[..message.find("reasons: ").unwrap() + "reasons: ".len()];
                        got["message"].as_str().is_some_and(|m| m.starts_with(start))
                    }
                };
            if !fits {
                failures.push(format!("{name}: {answer}, expected {expected}"));
            }
            continue;
        }

        if let Err(difference) = same(&answer, expected, "$") {
            failures.push(format!("{name}: {difference}"));
        }
        // The arguments reached the service whole, and the Rust types give them back as the app sent them.
        let calls = service.calls.lock().unwrap().clone();
        match calls.as_slice() {
            [(method, arguments)] if method == request["method"].as_str().unwrap() => {
                if let Err(difference) = same(arguments, &request["params"], "params") {
                    failures.push(format!("{name}: {difference}"));
                }
            }
            other => failures.push(format!("{name}: the service got {other:?}")),
        }
    }
    connection.close().unwrap();
    assert!(
        failures.is_empty(),
        "{} of {} calls differ:\n{}",
        failures.len(),
        calls.len(),
        failures.join("\n")
    );
}

#[test]
fn every_event_is_sent_as_the_csharp_service_sends_it() {
    let service = Scripted::new();
    let mut connection = Connection::open(service.clone());
    let mut failures = Vec::new();
    let events: Vec<_> = fixtures("wire")
        .into_iter()
        .filter(|(name, _)| name.starts_with("event-"))
        .collect();

    for (name, fixture) in &events {
        let expected = body(fixture, "Notification");
        let payload = expected["params"][0].clone();
        let event = match expected["method"].as_str().unwrap() {
            "TelemetryUpdated" => ToolkitEvent::TelemetryUpdated(Box::new(serde_json::from_value(payload).unwrap())),
            "NoticeRaised" => ToolkitEvent::NoticeRaised(serde_json::from_value(payload).unwrap()),
            "SettingsChanged" => ToolkitEvent::SettingsChanged(Box::new(serde_json::from_value(payload).unwrap())),
            "StateChanged" => ToolkitEvent::StateChanged(Box::new(serde_json::from_value(payload).unwrap())),
            "SessionActionRequested" => ToolkitEvent::SessionActionRequested(serde_json::from_value(payload).unwrap()),
            other => panic!("{name}: no event {other}"),
        };
        // The connection subscribes as it starts: raise until it hears.
        service.hub.raise(&event);
        let (names, notification) = connection.next();
        if names != headers(fixture, "Notification") {
            failures.push(format!("{name}: headers {names:?}"));
        }
        if let Err(difference) = same(&notification, expected, "$") {
            failures.push(format!("{name}: {difference}"));
        }
    }
    connection.close().unwrap();
    assert!(
        failures.is_empty(),
        "{} of {} events differ:\n{}",
        failures.len(),
        events.len(),
        failures.join("\n")
    );
}

/// The fixtures cover the whole contract, and the contract is the C# interface's: a method or event added on one side
/// only fails here.
#[test]
fn the_fixtures_cover_every_method_and_event() {
    let names: Vec<String> = fixtures("wire").into_iter().map(|(name, _)| name).collect();
    for (method, _) in METHODS {
        assert!(names.iter().any(|n| n == method), "no fixture for {method}");
    }
    for event in ToolkitEvent::NAMES {
        assert!(
            names.iter().any(|n| *n == format!("event-{event}")),
            "no fixture for the event {event}"
        );
    }
    for name in &names {
        let base = name.split('.').next().unwrap();
        let known = METHODS.iter().any(|(m, _)| *m == base)
            || base.starts_with("error-")
            || ToolkitEvent::NAMES.iter().any(|e| base == format!("event-{e}"));
        assert!(known, "{name} is a fixture for nothing the Rust contract has");
    }
    assert_eq!(METHODS.len(), 33, "IToolkitService has 33 methods");
}

/// The `.populated` fixtures set every member that can be null (the C# recorder checks it too), so each of those members
/// has been read and written with a value by the tests above.
#[test]
fn the_populated_fixtures_have_no_nulls() {
    fn nulls(value: &Value, path: &str, found: &mut Vec<String>) {
        match value {
            Value::Null => found.push(path.to_owned()),
            Value::Array(items) => {
                for (i, item) in items.iter().enumerate() {
                    nulls(item, &format!("{path}[{i}]"), found);
                }
            }
            Value::Object(members) => {
                for (name, member) in members {
                    nulls(member, &format!("{path}.{name}"), found);
                }
            }
            _ => {}
        }
    }
    let populated: Vec<_> = fixtures("wire")
        .into_iter()
        .filter(|(name, _)| name.ends_with(".populated"))
        .collect();
    assert_eq!(populated.len(), 7);
    let mut found = Vec::new();
    for (name, fixture) in &populated {
        if let Some(notification) = fixture.get("Notification") {
            nulls(&notification["Body"]["params"], name, &mut found);
            continue;
        }
        nulls(&body(fixture, "Request")["params"], name, &mut found);
        match &body(fixture, "Response")["result"] {
            Value::Null => {}
            result => nulls(result, name, &mut found),
        }
    }
    assert!(found.is_empty(), "null members: {found:?}");
}

/// What the app never sends, answered as the C# engine would: a call by the short name, a number with no name, a null
/// object, and calls the size limit cuts off.
#[test]
fn odd_calls_are_answered_as_csharp_answers_them() {
    let service = Scripted::new();
    let mut connection = Connection::open(service.clone());
    let mut call = |request: Value| {
        send(&mut connection.to_service, &request);
        connection.next().1
    };

    *service.answer.lock().unwrap() = Value::Bool(true);
    let short = call(serde_json::json!({"jsonrpc":"2.0","id":1,"method":"GetCoolBoost","params":[]}));
    assert_eq!(short["result"], Value::Bool(true));

    let named = call(serde_json::json!({"jsonrpc":"2.0","id":2,"method":"SetCoolBoostAsync","params":{"on":true}}));
    assert_eq!(named["result"], Value::Null);
    assert_eq!(service.calls.lock().unwrap().last().unwrap().0, "SetCoolBoostAsync");

    service.calls.lock().unwrap().clear();
    let undefined = call(serde_json::json!({"jsonrpc":"2.0","id":3,"method":"SetGpuModeAsync","params":[7]}));
    assert_eq!(undefined["result"], Value::Bool(false));
    let undefined = call(serde_json::json!({"jsonrpc":"2.0","id":4,"method":"SetFanModeAsync","params":[99, true]}));
    assert_eq!(undefined["result"], Value::Null);
    assert!(
        service.calls.lock().unwrap().is_empty(),
        "the engine never sees a number with no name"
    );

    let null = call(serde_json::json!({"jsonrpc":"2.0","id":5,"method":"SetSettingsAsync","params":[null]}));
    assert_eq!(null["error"]["code"], codes::INVOCATION_ERROR);
    assert_eq!(null["error"]["message"], "Value cannot be null. (Parameter 'settings')");
    connection.close().unwrap();
}

#[test]
fn a_message_over_the_limit_closes_the_connection() {
    use std::io::{Read, Write};
    let connection = Connection::open(Scripted::new());
    let Connection {
        mut to_service,
        mut from_service,
        serving,
    } = connection;
    write!(
        to_service,
        "Content-Length: {}\r\n\r\n",
        acertoolkit_contract::MAX_REQUEST_BYTES + 1
    )
    .unwrap();
    let error = serving.join().unwrap().unwrap_err();
    assert_eq!(error.kind(), std::io::ErrorKind::InvalidData);
    assert!(
        error.to_string().contains("over the pipe's limit of 47715244 bytes"),
        "{error}"
    );
    let mut rest = Vec::new();
    from_service.read_to_end(&mut rest).unwrap();
    assert!(rest.is_empty(), "nothing is answered");
}
