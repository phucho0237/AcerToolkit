//! What crosses `\\.\pipe\AcerToolkit` between the service and the WPF app, and what the service keeps in
//! `C:\ProgramData\AcerToolkit\settings.json`, exactly as the C# service (AcerToolkit.Lib's `Ipc` and `Settings`) has
//! it: the types ([`service`], [`settings`], ...), the JSON-RPC they travel in ([`rpc`]) and the pipe itself
//! ([`pipe`]). The app can't tell this from the C# service: `tests/contract.rs` checks it against messages recorded
//! from the C# service (`tests/fixtures`, written by the C# tests' `WireFixtureTests`).
//!
//! The framing ([`framing`]) is StreamJsonRpc's, and the values are written as System.Text.Json writes them ([`wire`],
//! [`dotnet`]). Nothing here depends on OpenSense's crates; files that took code from OpenSense say so in their header.

pub mod boot;
pub mod dotnet;
pub mod framing;
pub mod hardware;
pub mod limit;
pub mod machine;
pub mod monitoring;
pub mod pipe;
pub mod rpc;
pub mod service;
pub mod settings;
pub mod wire;

/// The pipe's name: `\\.\pipe\AcerToolkit`.
pub const PIPE_NAME: &str = "AcerToolkit";

/// The Windows service, as Setup registers it.
pub const SERVICE_NAME: &str = "AcerToolkit";

/// Raised whenever [`service::ToolkitService`] changes incompatibly; app and service must agree (C#'s
/// `ToolkitPipe.ProtocolVersion`).
pub const PROTOCOL_VERSION: i32 = 1;

/// The largest message the service reads from a client: the largest boot logo in base64, with 1 MiB for the rest of the
/// request (C#'s `ToolkitPipe.MaxRequestBytes`, 47 715 244 bytes). Anything larger closes that client's connection.
pub const MAX_REQUEST_BYTES: u64 = boot::MAX_BYTES.div_ceil(3) * 4 + 1024 * 1024;

#[cfg(test)]
mod tests {
    #[test]
    fn the_request_limit_is_the_csharp_services() {
        // (35_000_000 + 2) / 3 * 4 + 1024 * 1024, as C# computes it.
        assert_eq!(super::MAX_REQUEST_BYTES, 47_715_244);
    }
}
