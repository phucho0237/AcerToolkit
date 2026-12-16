// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/WmiTransport.cs.
//! Calls to the Acer firmware's WMI classes in `root\WMI`, as C#'s `IWmiTransport` and `WmiTransport`
//! (Hardware/WmiTransport.cs). [`super::fake::FakeTransport`] stands in for it in tests.
//!
//! Every error WMI raises comes out as a [`WmiError`], and the calls that fail in a row are counted, so the engine can
//! see when the connection itself has gone bad (WMI restarted, a stale instance) and [`Transport::reset`] it.

use std::collections::HashMap;
use std::fmt;

use windows::Win32::System::Wmi::{IWbemClassObject, IWbemServices, WBEM_GENERIC_FLAG_TYPE};
use windows::core::{BSTR, HSTRING};

use crate::com::{self, Value, Variant, cim};

/// A firmware call that failed, as C#'s `AcerWmiException` and `AcerWmiAccessDeniedException`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum WmiError {
    /// Only administrators (SYSTEM) may call the firmware: the one error every caller passes on.
    AccessDenied,
    /// Anything else: WMI failed, the class is missing, a parameter doesn't fit.
    Failed(String),
}

impl fmt::Display for WmiError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            WmiError::AccessDenied => {
                f.write_str("Administrator rights are required to access the Acer firmware interface.")
            }
            WmiError::Failed(message) => f.write_str(message),
        }
    }
}

impl std::error::Error for WmiError {}

impl crate::log::Error for WmiError {
    fn type_name(&self) -> &'static str {
        match self {
            WmiError::AccessDenied => "AcerWmiAccessDeniedException",
            WmiError::Failed(_) => "AcerWmiException",
        }
    }
}

pub type WmiResult<T> = Result<T, WmiError>;

/// What a method whose parameters include byte arrays answers: its status (0 if it has none) and its byte array.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ArrayResult {
    pub status: u64,
    pub data: Option<Vec<u8>>,
}

/// A named input: an integer (converted to the parameter's type), a byte array or a string.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Arg {
    Int(u64),
    Bytes(Vec<u8>),
    Text(String),
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Argument {
    pub name: &'static str,
    pub value: Arg,
}

impl Argument {
    pub fn int(name: &'static str, value: u64) -> Self {
        Argument {
            name,
            value: Arg::Int(value),
        }
    }

    pub fn bytes(name: &'static str, value: Vec<u8>) -> Self {
        Argument {
            name,
            value: Arg::Bytes(value),
        }
    }
}

/// An output of a method called with [`Transport::invoke_named`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Output {
    Int(u64),
    Bytes(Vec<u8>),
    Text(String),
}

/// The outputs of a method called with [`Transport::invoke_named`], by name in any case (C#'s `WmiOutputs`).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Outputs(pub Vec<(String, Output)>);

impl Outputs {
    fn find(&self, name: &str) -> Option<&Output> {
        self.0
            .iter()
            .find(|(n, _)| n.eq_ignore_ascii_case(name))
            .map(|(_, v)| v)
    }

    /// An integer output, or `None` if the method has none by that name.
    pub fn value(&self, name: &str) -> Option<u64> {
        match self.find(name)? {
            Output::Int(value) => Some(*value),
            _ => None,
        }
    }

    pub fn bytes(&self, name: &str) -> Option<&[u8]> {
        match self.find(name)? {
            Output::Bytes(bytes) => Some(bytes),
            _ => None,
        }
    }

    pub fn text(&self, name: &str) -> Option<&str> {
        match self.find(name)? {
            Output::Text(text) => Some(text),
            _ => None,
        }
    }
}

impl fmt::Display for Outputs {
    /// `name=0x1 bytes=[0A0B] text="x"`, by name in ordinal order, as C#'s `WmiOutputs.ToString`.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let mut sorted: Vec<&(String, Output)> = self.0.iter().collect();
        sorted.sort_by(|a, b| a.0.cmp(&b.0));
        let parts: Vec<String> = sorted
            .iter()
            .map(|(name, value)| match value {
                Output::Bytes(bytes) => format!("{name}=[{}]", hex(bytes)),
                Output::Text(text) => format!("{name}=\"{text}\""),
                Output::Int(value) => format!("{name}=0x{value:X}"),
            })
            .collect();
        f.write_str(&parts.join(" "))
    }
}

/// Bytes as upper-case hex, as C#'s `Convert.ToHexString`.
pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02X}")).collect()
}

/// Calls methods on the Acer ACPI-WMI classes (C#'s `IWmiTransport`).
pub trait Transport: Send {
    fn is_class_available(&mut self, class: &str) -> WmiResult<bool>;

    /// A method with one integer input; its integer output.
    fn invoke(&mut self, class: &str, method: &str, input: u64) -> WmiResult<u64>;

    /// A method whose input is a byte array (or that has none); its status and byte array.
    fn invoke_array(&mut self, class: &str, method: &str, input: Option<&[u8]>) -> WmiResult<ArrayResult>;

    /// A method with several parameters, by name; all of its outputs.
    fn invoke_named(&mut self, class: &str, method: &str, inputs: &[Argument]) -> WmiResult<Outputs>;

    /// WMI calls in a row that failed. A firmware that answers, even to refuse, is not a failure; a call that works sets
    /// this back to 0, and so does [`Transport::reset`].
    fn consecutive_failures(&self) -> u32;

    /// Drops the cached instances and the connection to WMI; the next call connects again.
    fn reset(&mut self);
}

const NAMESPACE: &str = r"root\WMI";

/// A class's first instance: its path, for calls, and its class, for the methods' parameters.
struct Instance {
    path: BSTR,
    class: IWbemClassObject,
}

/// What can go wrong in one WMI operation: WMI's own errors are counted; the transport's are passed on as they are.
enum OpError {
    Wmi(windows::core::Error),
    Own(WmiError),
}

impl From<windows::core::Error> for OpError {
    fn from(error: windows::core::Error) -> Self {
        OpError::Wmi(error)
    }
}

impl From<WmiError> for OpError {
    fn from(error: WmiError) -> Self {
        OpError::Own(error)
    }
}

/// The real transport, over WMI (C#'s `WmiTransport`). Calls are serialised by `&mut self`: the firmware is not
/// re-entrant.
pub struct WmiTransport {
    services: Option<IWbemServices>,
    instances: HashMap<String, Option<Instance>>,
    failures: u32,
}

// SAFETY: WMI's objects are created in the multithreaded apartment the process joins (`com::init`), where they may be
// used from any thread; `&mut self` keeps one call at a time.
unsafe impl Send for WmiTransport {}

impl Default for WmiTransport {
    fn default() -> Self {
        Self::new()
    }
}

impl WmiTransport {
    pub fn new() -> Self {
        com::init();
        WmiTransport {
            services: None,
            instances: HashMap::new(),
            failures: 0,
        }
    }

    fn services(&mut self) -> windows::core::Result<IWbemServices> {
        if let Some(services) = &self.services {
            return Ok(services.clone());
        }
        let services = com::connect(NAMESPACE)?;
        self.services = Some(services.clone());
        Ok(services)
    }

    /// Runs one operation: WMI's errors come out as [`WmiError`] and are counted; the transport's own (a missing class,
    /// a parameter that doesn't fit) are passed on, and not counted (C#'s `Guard`).
    fn guard<T>(&mut self, what: &str, operation: impl FnOnce(&mut Self) -> Result<T, OpError>) -> WmiResult<T> {
        match operation(self) {
            Ok(result) => {
                self.failures = 0;
                Ok(result)
            }
            Err(OpError::Own(error)) => Err(error),
            Err(OpError::Wmi(error)) => {
                self.failures += 1;
                Err(wmi_error(what, error.code().0))
            }
        }
    }

    /// The class's first instance, cached, or `None` when the class is missing. Other errors aren't cached.
    fn instance(&mut self, class: &str) -> Result<Option<&Instance>, OpError> {
        let key = class.to_ascii_lowercase();
        if !self.instances.contains_key(&key) {
            let services = self.services()?;
            let found = match first_instance(&services, class) {
                Ok(found) => found,
                Err(error) if is_missing(error.code().0) => None,
                Err(error) => return Err(error.into()),
            };
            self.instances.insert(key.clone(), found);
        }
        Ok(self.instances[&key].as_ref())
    }

    /// Calls `method` with the parameters `fill` puts in, and gives its outputs to `read`.
    fn call<T>(
        &mut self,
        class: &str,
        method: &str,
        fill: impl FnOnce(Option<&IWbemClassObject>) -> Result<(), OpError>,
        read: impl FnOnce(&IWbemClassObject) -> Result<T, OpError>,
    ) -> WmiResult<T> {
        self.guard(&format!("{class}.{method}"), |transport| {
            let services = transport.services()?;
            let Some(instance) = transport.instance(class)? else {
                return Err(WmiError::Failed(format!("WMI class {class} is not present on this machine.")).into());
            };
            let name = HSTRING::from(method);
            let mut in_signature = None;
            // SAFETY: COM calls on objects this transport holds; the out parameters live for each call.
            unsafe {
                instance
                    .class
                    .GetMethod(&name, 0, &mut in_signature, std::ptr::null_mut())?;
                let in_params = match &in_signature {
                    Some(signature) => Some(signature.SpawnInstance(0)?),
                    None => None,
                };
                fill(in_params.as_ref())?;
                let mut out = None;
                services.ExecMethod(
                    &instance.path,
                    &BSTR::from(method),
                    WBEM_GENERIC_FLAG_TYPE(0),
                    None,
                    in_params.as_ref(),
                    Some(&mut out),
                    None,
                )?;
                match out {
                    Some(out) => read(&out),
                    None => Err(WmiError::Failed(format!("{class}.{method} returned nothing.")).into()),
                }
            }
        })
    }
}

fn first_instance(services: &IWbemServices, class: &str) -> windows::core::Result<Option<Instance>> {
    let Some(object) = com::query(services, &format!("SELECT * FROM {class}"))?
        .next()
        .transpose()?
    else {
        return Ok(None);
    };
    let Value::Text(path) = com::get(&object, "__RELPATH")? else {
        return Ok(None);
    };
    let mut definition = None;
    // SAFETY: a COM call whose out parameter lives for the call.
    unsafe {
        services.GetObject(
            &BSTR::from(class),
            WBEM_GENERIC_FLAG_TYPE(0),
            None,
            Some(&mut definition),
            None,
        )?;
    }
    Ok(definition.map(|class| Instance {
        path: BSTR::from(path),
        class,
    }))
}

/// `WBEM_E_INVALID_CLASS` or `WBEM_E_NOT_FOUND`: the class isn't there.
fn is_missing(hr: i32) -> bool {
    matches!(hr as u32, 0x8004_1010 | 0x8004_1002)
}

/// A failed WMI call as C# words it: `{what} failed: {ManagementStatus}` for WMI's own errors, `0x{HRESULT}` for COM's.
fn wmi_error(what: &str, hr: i32) -> WmiError {
    let code = hr as u32;
    if code == 0x8004_1003 || code == 0x8007_0005 {
        return WmiError::AccessDenied;
    }
    if (0x8004_1000..0x8004_2000).contains(&code) {
        let status = management_status(code).map_or_else(|| hr.to_string(), str::to_owned);
        return WmiError::Failed(format!("{what} failed: {status}"));
    }
    WmiError::Failed(format!("{what} failed: 0x{code:08X}"))
}

/// .NET's `ManagementStatus` names for WMI's commonest errors.
fn management_status(code: u32) -> Option<&'static str> {
    Some(match code {
        0x8004_1001 => "Failed",
        0x8004_1002 => "NotFound",
        0x8004_1004 => "ProviderFailure",
        0x8004_1005 => "TypeMismatch",
        0x8004_1006 => "OutOfMemory",
        0x8004_1007 => "InvalidContext",
        0x8004_1008 => "InvalidParameter",
        0x8004_1009 => "NotAvailable",
        0x8004_100A => "CriticalError",
        0x8004_100C => "NotSupported",
        0x8004_100E => "InvalidNamespace",
        0x8004_100F => "InvalidObject",
        0x8004_1010 => "InvalidClass",
        0x8004_1011 => "ProviderNotFound",
        0x8004_1013 => "ProviderLoadFailure",
        0x8004_1014 => "InitializationFailure",
        0x8004_1015 => "TransportFailure",
        0x8004_1016 => "InvalidOperation",
        0x8004_1017 => "InvalidQuery",
        0x8004_102E => "InvalidMethod",
        0x8004_102F => "InvalidMethodParameters",
        0x8004_1032 => "CallCanceled",
        0x8004_1033 => "ShuttingDown",
        _ => return None,
    })
}

/// The integer a method answers, by name rather than by WMI's order: `gmOutput` for the payload, `gmReturn` for the
/// status where the payload is an array; otherwise its only scalar output. `None` when it has none (only
/// `ReturnValue`). C#'s `WmiValues.Scalar`.
pub fn scalar(outputs: &[(String, Value)], status_only: bool) -> WmiResult<Option<u64>> {
    let candidates: Vec<&(String, Value)> = outputs
        .iter()
        .filter(|(name, value)| *value != Value::Null && !name.eq_ignore_ascii_case("ReturnValue"))
        .collect();
    if candidates.is_empty() {
        return Ok(None);
    }
    let wanted = if status_only { "gmReturn" } else { "gmOutput" };
    let chosen = match candidates.iter().find(|(name, _)| name.eq_ignore_ascii_case(wanted)) {
        Some(named) => *named,
        None if candidates.len() > 1 => {
            let names: Vec<&str> = candidates.iter().map(|(n, _)| n.as_str()).collect();
            return Err(WmiError::Failed(format!(
                "Ambiguous firmware outputs: {}.",
                names.join(", ")
            )));
        }
        None => candidates[0],
    };
    match &chosen.1 {
        Value::Unsigned(value) => Ok(Some(*value)),
        Value::Signed(value) if *value >= 0 => Ok(Some(*value as u64)),
        _ => Err(WmiError::Failed(format!(
            "Firmware output {} is not an integer.",
            chosen.0
        ))),
    }
}

/// The CIM type's name, as C#'s `CimType` writes it.
fn cim_name(cim_type: i32) -> String {
    match cim_type & !cim::FLAG_ARRAY {
        cim::UINT8 => "UInt8".into(),
        cim::UINT16 => "UInt16".into(),
        cim::UINT32 => "UInt32".into(),
        cim::UINT64 => "UInt64".into(),
        cim::SINT8 => "SInt8".into(),
        cim::SINT16 => "SInt16".into(),
        cim::SINT32 => "SInt32".into(),
        cim::SINT64 => "SInt64".into(),
        cim::STRING => "String".into(),
        cim::BOOLEAN => "Boolean".into(),
        cim::OBJECT => "Object".into(),
        other => other.to_string(),
    }
}

/// A value for a parameter of CIM type `cim_type`: integers in range, byte arrays as they are (C#'s `ToCim`).
fn to_variant(cim_type: i32, value: &Arg) -> WmiResult<Variant> {
    let array = cim_type & cim::FLAG_ARRAY != 0;
    let base = cim_type & !cim::FLAG_ARRAY;
    let doesnt_fit = |shown: String| WmiError::Failed(format!("{shown} does not fit a {} parameter.", cim_name(base)));
    match (base, array, value) {
        (cim::STRING, false, Arg::Text(text)) => Ok(Variant::bstr(text)),
        (cim::UINT8, true, Arg::Bytes(bytes)) => Ok(Variant::bytes(bytes)),
        (_, true, _) => Err(WmiError::Failed(format!(
            "Cannot pass {} as a {} array.",
            match value {
                Arg::Int(_) => "UInt64",
                Arg::Bytes(_) => "Byte[]",
                Arg::Text(_) => "String",
            },
            cim_name(base)
        ))),
        (cim::UINT8, false, Arg::Int(v)) => u8::try_from(*v).map(Variant::u8).map_err(|_| doesnt_fit(v.to_string())),
        (cim::UINT16, false, Arg::Int(v)) => u16::try_from(*v)
            .map(|v| Variant::i4(i32::from(v)))
            .map_err(|_| doesnt_fit(v.to_string())),
        (cim::UINT32, false, Arg::Int(v)) => u32::try_from(*v)
            .map(|v| Variant::i4(v as i32))
            .map_err(|_| doesnt_fit(v.to_string())),
        (cim::UINT64, false, Arg::Int(v)) => Ok(Variant::bstr(&v.to_string())),
        (cim::UINT8 | cim::UINT16 | cim::UINT32 | cim::UINT64, false, Arg::Bytes(_) | Arg::Text(_)) => {
            Err(doesnt_fit("The value".into()))
        }
        _ => Err(WmiError::Failed(format!(
            "Parameters of type {} are not supported.",
            cim_name(base)
        ))),
    }
}

/// Puts `variant` in the parameter `name`.
fn put(params: &IWbemClassObject, name: &str, variant: &Variant) -> windows::core::Result<()> {
    // SAFETY: the VARIANT outlives the call, which copies it.
    unsafe { params.Put(&HSTRING::from(name), 0, &variant.0, 0) }
}

impl Transport for WmiTransport {
    fn is_class_available(&mut self, class: &str) -> WmiResult<bool> {
        self.guard(&format!("Looking for {class}"), |transport| {
            Ok(transport.instance(class)?.is_some())
        })
    }

    fn invoke(&mut self, class: &str, method: &str, input: u64) -> WmiResult<u64> {
        self.call(
            class,
            method,
            |params| {
                let params = params.ok_or_else(|| WmiError::Failed(format!("{class}.{method} takes no input.")))?;
                let declared = com::properties(params)?;
                let [(name, cim_type, _)] = declared.as_slice() else {
                    return Err(WmiError::Failed(format!("{class}.{method} takes more than one input.")).into());
                };
                // Truncated to the parameter's width, as C#'s casts do.
                let variant = match *cim_type {
                    cim::UINT8 => Variant::u8(input as u8),
                    cim::UINT16 => Variant::i4(i32::from(input as u16)),
                    cim::UINT32 => Variant::i4(input as u32 as i32),
                    _ => Variant::bstr(&input.to_string()),
                };
                put(params, name, &variant)?;
                Ok(())
            },
            |out| {
                let outputs = scalars(out)?;
                scalar(&outputs, false)?
                    .ok_or_else(|| WmiError::Failed(format!("{class}.{method} returned no output value.")).into())
            },
        )
    }

    fn invoke_array(&mut self, class: &str, method: &str, input: Option<&[u8]>) -> WmiResult<ArrayResult> {
        self.call(
            class,
            method,
            |params| {
                let (Some(input), Some(params)) = (input, params) else {
                    return Ok(());
                };
                let declared = com::properties(params)?;
                let [(name, _, _)] = declared.as_slice() else {
                    return Err(WmiError::Failed(format!("{class}.{method} takes more than one input.")).into());
                };
                put(params, name, &Variant::bytes(input))?;
                Ok(())
            },
            |out| {
                let all = com::properties(out)?;
                let status = scalar(&scalars(out)?, true)?.unwrap_or(0);
                let data = all.into_iter().find_map(|(_, _, value)| match value {
                    Value::Bytes(bytes) => Some(bytes),
                    _ => None,
                });
                Ok(ArrayResult { status, data })
            },
        )
    }

    fn invoke_named(&mut self, class: &str, method: &str, inputs: &[Argument]) -> WmiResult<Outputs> {
        self.call(
            class,
            method,
            |params| {
                let declared = match params {
                    Some(params) => com::properties(params)?,
                    None => Vec::new(),
                };
                for input in inputs {
                    let Some((name, cim_type, _)) =
                        declared.iter().find(|(n, _, _)| n.eq_ignore_ascii_case(input.name))
                    else {
                        return Err(
                            WmiError::Failed(format!("{class}.{method} has no parameter {}.", input.name)).into(),
                        );
                    };
                    let variant = to_variant(*cim_type, &input.value)?;
                    if let Some(params) = params {
                        put(params, name, &variant)?;
                    }
                }
                Ok(())
            },
            |out| {
                Ok(Outputs(
                    com::properties(out)?
                        .into_iter()
                        .filter(|(name, _, _)| name != "ReturnValue")
                        .filter_map(|(name, _, value)| {
                            let output = match value {
                                Value::Text(text) => Output::Text(text),
                                Value::Bytes(bytes) => Output::Bytes(bytes),
                                Value::Unsigned(value) => Output::Int(value),
                                _ => return None,
                            };
                            Some((name, output))
                        })
                        .collect(),
                ))
            },
        )
    }

    fn consecutive_failures(&self) -> u32 {
        self.failures
    }

    fn reset(&mut self) {
        self.instances.clear();
        self.services = None;
        self.failures = 0;
    }
}

/// The outputs that aren't arrays, by name (C#'s `Outputs`).
fn scalars(out: &IWbemClassObject) -> windows::core::Result<Vec<(String, Value)>> {
    Ok(com::properties(out)?
        .into_iter()
        .filter(|(_, cim_type, _)| cim_type & cim::FLAG_ARRAY == 0)
        .map(|(name, _, value)| (name, value))
        .collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn outputs(values: &[(&str, Value)]) -> Vec<(String, Value)> {
        values.iter().map(|(n, v)| ((*n).to_owned(), v.clone())).collect()
    }

    #[test]
    fn the_scalar_output_is_found_by_name() {
        let named = outputs(&[("gmReturn", Value::Unsigned(1)), ("gmOutput", Value::Unsigned(0x22))]);
        assert_eq!(scalar(&named, false), Ok(Some(0x22)));
        assert_eq!(scalar(&named, true), Ok(Some(1)));
        let single = outputs(&[("ReturnValue", Value::Unsigned(9)), ("Out", Value::Signed(5))]);
        assert_eq!(scalar(&single, false), Ok(Some(5)));
        assert_eq!(
            scalar(&outputs(&[("ReturnValue", Value::Unsigned(9))]), false),
            Ok(None)
        );
        assert!(scalar(&outputs(&[("A", Value::Unsigned(1)), ("B", Value::Unsigned(2))]), false).is_err());
        assert!(scalar(&outputs(&[("Out", Value::Signed(-1))]), false).is_err());
    }

    #[test]
    fn errors_are_worded_as_csharp_words_them() {
        assert_eq!(
            wmi_error("AcerGamingFunction.GetGamingSysInfo", 0x8004_102E_u32 as i32).to_string(),
            "AcerGamingFunction.GetGamingSysInfo failed: InvalidMethod"
        );
        assert_eq!(
            wmi_error("X.Y", 0x8001_0108_u32 as i32).to_string(),
            "X.Y failed: 0x80010108"
        );
        assert_eq!(wmi_error("X.Y", 0x8004_1003_u32 as i32), WmiError::AccessDenied);
        assert_eq!(
            wmi_error("X.Y", 0x8004_1999_u32 as i32).to_string(),
            "X.Y failed: -2147214951"
        );
    }

    #[test]
    fn outputs_are_written_as_csharp_writes_them() {
        let outputs = Outputs(vec![
            ("uReturn".into(), Output::Bytes(vec![0, 0])),
            ("uFunctionList".into(), Output::Int(3)),
            ("Text".into(), Output::Text("x".into())),
        ]);
        assert_eq!(outputs.to_string(), "Text=\"x\" uFunctionList=0x3 uReturn=[0000]");
        assert_eq!(outputs.value("UFUNCTIONLIST"), Some(3));
    }

    #[test]
    fn parameters_get_values_that_fit() {
        assert!(to_variant(cim::UINT8, &Arg::Int(255)).is_ok());
        assert_eq!(
            to_variant(cim::UINT8, &Arg::Int(256)).err().unwrap().to_string(),
            "256 does not fit a UInt8 parameter."
        );
        assert!(to_variant(cim::UINT8 | cim::FLAG_ARRAY, &Arg::Bytes(vec![0; 2])).is_ok());
        assert!(to_variant(cim::UINT32 | cim::FLAG_ARRAY, &Arg::Bytes(vec![0; 2])).is_err());
    }

    #[test]
    fn a_pc_without_the_firmware_has_no_class_and_no_failures() {
        let mut transport = WmiTransport::new();
        assert_eq!(transport.is_class_available("AcerGamingFunctionNotHere"), Ok(false));
        assert_eq!(transport.consecutive_failures(), 0);
        assert_eq!(
            transport.invoke("AcerGamingFunctionNotHere", "GetGamingSysInfo", 0),
            Err(WmiError::Failed(
                "WMI class AcerGamingFunctionNotHere is not present on this machine.".into()
            ))
        );
        assert_eq!(transport.consecutive_failures(), 0);
    }
}
