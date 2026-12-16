//! COM and WMI, as `System.Management` gives them to C#: a connection to a namespace, queries, and values read from and
//! written to WMI objects with the types C# sees (`byte`, `ushort`, `uint` and `ulong` for unsigned integers, `byte[]`,
//! strings, embedded objects).
//!
//! The process joins the multithreaded apartment once ([`init`]), so every thread may use WMI without initialising COM
//! itself, and WMI's objects may move between threads.

use std::mem::ManuallyDrop;
use std::sync::Once;

use windows::Win32::Foundation::VARIANT_BOOL;
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, CoCreateInstance, CoIncrementMTAUsage, CoInitializeSecurity, CoSetProxyBlanket, EOAC_NONE,
    RPC_C_AUTHN_LEVEL_CALL, RPC_C_AUTHN_LEVEL_DEFAULT, RPC_C_IMP_LEVEL_IMPERSONATE, SAFEARRAY,
};
use windows::Win32::System::Ole::{
    SafeArrayAccessData, SafeArrayCreateVector, SafeArrayGetLBound, SafeArrayGetUBound, SafeArrayGetVartype,
    SafeArrayUnaccessData,
};
use windows::Win32::System::Variant::{
    VARENUM, VARIANT, VT_ARRAY, VT_BOOL, VT_BSTR, VT_EMPTY, VT_I1, VT_I2, VT_I4, VT_I8, VT_NULL, VT_UI1, VT_UI2,
    VT_UI4, VT_UI8, VT_UNKNOWN, VariantClear,
};
use windows::Win32::System::Wmi::{
    IEnumWbemClassObject, IWbemClassObject, IWbemLocator, IWbemServices, WBEM_FLAG_FORWARD_ONLY,
    WBEM_FLAG_NONSYSTEM_ONLY, WBEM_FLAG_RETURN_IMMEDIATELY, WBEM_INFINITE, WbemLocator,
};
use windows::core::{BSTR, HRESULT, IUnknown, Interface, PCWSTR};

/// `RPC_C_AUTHN_WINNT` and `RPC_C_AUTHZ_NONE`.
const AUTHN_WINNT: u32 = 10;
const AUTHZ_NONE: u32 = 0;

static INIT: Once = Once::new();

/// Joins the process to the multithreaded apartment and sets COM's security as WMI's samples do (impersonation, which
/// WMI's providers need). Every function here calls it; calling it again does nothing.
pub fn init() {
    INIT.call_once(|| {
        // SAFETY: plain calls; the cookie is kept for the life of the process (it is never released).
        unsafe {
            let _ = CoIncrementMTAUsage();
            // Fails with RPC_E_TOO_LATE when something already set it: then that stays.
            let _ = CoInitializeSecurity(
                None,
                -1,
                None,
                None,
                RPC_C_AUTHN_LEVEL_DEFAULT,
                RPC_C_IMP_LEVEL_IMPERSONATE,
                None,
                EOAC_NONE,
                None,
            );
        }
    });
}

/// A connection to a WMI namespace, e.g. `root\WMI` (C#'s `ManagementScope`).
pub fn connect(namespace: &str) -> windows::core::Result<IWbemServices> {
    init();
    // SAFETY: COM calls on interfaces this function owns; the proxy's security is set as for every WMI call.
    unsafe {
        let locator: IWbemLocator = CoCreateInstance(&WbemLocator, None, CLSCTX_INPROC_SERVER)?;
        let services = locator.ConnectServer(
            &BSTR::from(namespace),
            &BSTR::new(),
            &BSTR::new(),
            &BSTR::new(),
            0,
            &BSTR::new(),
            None,
        )?;
        CoSetProxyBlanket(
            &services,
            AUTHN_WINNT,
            AUTHZ_NONE,
            PCWSTR::null(),
            RPC_C_AUTHN_LEVEL_CALL,
            RPC_C_IMP_LEVEL_IMPERSONATE,
            None,
            EOAC_NONE,
        )?;
        Ok(services)
    }
}

/// Runs a WQL query, returning results as they come (`ReturnImmediately`, forward only, as `ManagementObjectSearcher`).
pub fn query(services: &IWbemServices, wql: &str) -> windows::core::Result<Objects> {
    // SAFETY: a COM call with BSTRs that outlive it.
    let enumerator = unsafe {
        services.ExecQuery(
            &BSTR::from("WQL"),
            &BSTR::from(wql),
            WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY,
            None,
        )?
    };
    Ok(Objects(enumerator))
}

/// A COM object handed to another thread. Every thread of this process is in the multithreaded apartment ([`init`]
/// keeps it alive), where WMI's proxies may be used from any thread.
pub struct Mta<T>(pub T);

// SAFETY: see above: MTA objects aren't tied to the thread that made them.
unsafe impl<T> Send for Mta<T> {}

impl<T> Mta<T> {
    /// The object, on the thread it was sent to (a method, so a closure takes the whole wrapper).
    pub fn into_inner(self) -> T {
        self.0
    }
}

/// Subscribes to an event query (`ManagementEventWatcher`): take the events with [`next_event`].
pub fn notification_query(services: &IWbemServices, wql: &str) -> windows::core::Result<IEnumWbemClassObject> {
    // SAFETY: a COM call with BSTRs that outlive it.
    unsafe {
        services.ExecNotificationQuery(
            &BSTR::from("WQL"),
            &BSTR::from(wql),
            WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY,
            None,
        )
    }
}

/// A query's results. An error (a missing class, WMI gone) can come with any of them.
pub struct Objects(IEnumWbemClassObject);

impl Iterator for Objects {
    type Item = windows::core::Result<IWbemClassObject>;

    fn next(&mut self) -> Option<Self::Item> {
        next_object(&self.0, WBEM_INFINITE).transpose()
    }
}

/// The next object, `Ok(None)` at the end; with a timeout in ms, `Ok(None)` too when it runs out (see [`is_timeout`]).
pub fn next_object(
    enumerator: &IEnumWbemClassObject,
    timeout_ms: i32,
) -> windows::core::Result<Option<IWbemClassObject>> {
    let mut objects = [None];
    let mut returned = 0u32;
    // SAFETY: one slot, filled by the call.
    let hr = unsafe { enumerator.Next(timeout_ms, &mut objects, &mut returned) };
    if hr.is_err() {
        return Err(hr.into());
    }
    Ok(if returned == 1 { objects[0].take() } else { None })
}

/// Waits for the next object of an event query: `Err` when WMI ended the subscription, `Ok(None)` when `timeout_ms`
/// went by without one.
pub fn next_event(
    enumerator: &IEnumWbemClassObject,
    timeout_ms: i32,
) -> windows::core::Result<Option<IWbemClassObject>> {
    next_object(enumerator, timeout_ms)
}

/// `WBEM_S_TIMEDOUT`.
pub fn is_timeout(hr: HRESULT) -> bool {
    hr.0 == 0x40004
}

/// A WMI value as C# reads it from a `ManagementBaseObject`.
#[derive(Clone, Debug, PartialEq)]
pub enum Value {
    Null,
    /// `byte`, `ushort`, `uint` or `ulong`.
    Unsigned(u64),
    /// `sbyte`, `short`, `int` or `long`.
    Signed(i64),
    Bool(bool),
    Text(String),
    Bytes(Vec<u8>),
    Texts(Vec<String>),
    Objects(Vec<ClassObject>),
    Object(ClassObject),
    /// Anything else (dates, reals, other arrays).
    Other,
}

impl Value {
    pub fn text(&self) -> Option<&str> {
        match self {
            Value::Text(text) => Some(text),
            _ => None,
        }
    }

    pub fn unsigned(&self) -> Option<u64> {
        match self {
            Value::Unsigned(value) => Some(*value),
            _ => None,
        }
    }
}

/// A WMI object (an embedded one, in a [`Value`]).
#[derive(Clone, Debug, PartialEq)]
pub struct ClassObject(pub IWbemClassObject);

/// CIM types (`CIMTYPE_ENUMERATION`).
pub mod cim {
    pub const SINT8: i32 = 16;
    pub const UINT8: i32 = 17;
    pub const SINT16: i32 = 2;
    pub const UINT16: i32 = 18;
    pub const SINT32: i32 = 3;
    pub const UINT32: i32 = 19;
    pub const SINT64: i32 = 20;
    pub const UINT64: i32 = 21;
    pub const BOOLEAN: i32 = 11;
    pub const STRING: i32 = 8;
    pub const OBJECT: i32 = 13;
    pub const FLAG_ARRAY: i32 = 0x2000;
}

/// A VARIANT that frees what it holds.
#[derive(Default)]
pub struct Variant(pub VARIANT);

impl Drop for Variant {
    fn drop(&mut self) {
        // SAFETY: the VARIANT is owned and valid (empty, or filled by a Windows call or a constructor here).
        unsafe {
            let _ = VariantClear(&mut self.0);
        }
    }
}

impl Variant {
    pub fn vt(&self) -> VARENUM {
        // SAFETY: reading the tag of a valid VARIANT.
        unsafe { self.0.Anonymous.Anonymous.vt }
    }

    fn with(vt: VARENUM, fill: impl FnOnce(&mut windows::Win32::System::Variant::VARIANT_0_0_0)) -> Self {
        let mut variant = VARIANT::default();
        // SAFETY: a zeroed VARIANT; the tag and the matching member are set together.
        unsafe {
            let inner = &mut *variant.Anonymous.Anonymous;
            inner.vt = vt;
            fill(&mut inner.Anonymous);
        }
        Variant(variant)
    }

    pub fn u8(value: u8) -> Self {
        Self::with(VT_UI1, |v| v.bVal = value)
    }

    /// A `uint16` or `uint32` property: WMI wants them as `VT_I4`.
    pub fn i4(value: i32) -> Self {
        Self::with(VT_I4, |v| v.lVal = value)
    }

    pub fn bstr(text: &str) -> Self {
        let text = BSTR::from(text);
        Self::with(VT_BSTR, |v| v.bstrVal = ManuallyDrop::new(text))
    }

    /// A `uint8[]` property.
    pub fn bytes(bytes: &[u8]) -> Self {
        // SAFETY: a new vector of `len` bytes, filled while its data is locked.
        unsafe {
            let array = SafeArrayCreateVector(VT_UI1, 0, bytes.len() as u32);
            if !array.is_null() && !bytes.is_empty() {
                let mut data = std::ptr::null_mut();
                if SafeArrayAccessData(array, &mut data).is_ok() {
                    std::ptr::copy_nonoverlapping(bytes.as_ptr(), data.cast::<u8>(), bytes.len());
                    let _ = SafeArrayUnaccessData(array);
                }
            }
            Self::with(VARENUM(VT_ARRAY.0 | VT_UI1.0), |v| v.parray = array)
        }
    }

    /// What C# reads from this VARIANT for a property of CIM type `cim` (0 when unknown: from the VARIANT's own type).
    pub fn value(&self, cim: i32) -> Value {
        let vt = self.vt();
        // SAFETY: each member is read only for the tag that says it holds it.
        unsafe {
            let v = &self.0.Anonymous.Anonymous.Anonymous;
            if vt == VT_EMPTY || vt == VT_NULL {
                return Value::Null;
            }
            if vt.0 & VT_ARRAY.0 != 0 {
                return array_value(v.parray);
            }
            let unsigned = matches!(cim, cim::UINT8 | cim::UINT16 | cim::UINT32 | cim::UINT64);
            match vt {
                VT_UI1 => Value::Unsigned(u64::from(v.bVal)),
                VT_UI2 => Value::Unsigned(u64::from(v.uiVal)),
                VT_UI4 => Value::Unsigned(u64::from(v.ulVal)),
                VT_UI8 => Value::Unsigned(v.ullVal),
                VT_I1 => Value::Signed(i64::from(v.cVal)),
                VT_I2 if cim == cim::UINT16 => Value::Unsigned(u64::from(v.iVal as u16)),
                VT_I2 => Value::Signed(i64::from(v.iVal)),
                VT_I4 if unsigned => Value::Unsigned(u64::from(v.lVal as u32)),
                VT_I4 => Value::Signed(i64::from(v.lVal)),
                VT_I8 => Value::Signed(v.llVal),
                VT_BOOL => Value::Bool(v.boolVal != VARIANT_BOOL(0)),
                VT_BSTR => {
                    let text = String::from_utf16_lossy(&v.bstrVal);
                    match cim {
                        cim::UINT64 => text.parse().map(Value::Unsigned).unwrap_or(Value::Other),
                        cim::SINT64 => text.parse().map(Value::Signed).unwrap_or(Value::Other),
                        _ => Value::Text(text),
                    }
                }
                VT_UNKNOWN => match v.punkVal.as_ref().and_then(|u| u.cast::<IWbemClassObject>().ok()) {
                    Some(object) => Value::Object(ClassObject(object)),
                    None => Value::Null,
                },
                _ => Value::Other,
            }
        }
    }
}

/// An array VARIANT's elements: bytes, strings or objects.
///
/// # Safety
/// `array` is a valid one-dimensional SAFEARRAY or null.
unsafe fn array_value(array: *mut SAFEARRAY) -> Value {
    if array.is_null() {
        return Value::Null;
    }
    // SAFETY: the caller's; the data is read only while locked, within the bounds the array gives.
    unsafe {
        let (Ok(vt), Ok(low), Ok(high)) = (
            SafeArrayGetVartype(array),
            SafeArrayGetLBound(array, 1),
            SafeArrayGetUBound(array, 1),
        ) else {
            return Value::Other;
        };
        let count = (high - low + 1).max(0) as usize;
        let mut data = std::ptr::null_mut();
        if SafeArrayAccessData(array, &mut data).is_err() {
            return Value::Other;
        }
        let value = match vt {
            VT_UI1 => Value::Bytes(std::slice::from_raw_parts(data.cast::<u8>(), count).to_vec()),
            VT_BSTR => Value::Texts(
                std::slice::from_raw_parts(data.cast::<BSTR>(), count)
                    .iter()
                    .map(|b| String::from_utf16_lossy(b))
                    .collect(),
            ),
            VT_UNKNOWN => Value::Objects(
                std::slice::from_raw_parts(data.cast::<Option<IUnknown>>(), count)
                    .iter()
                    .filter_map(|u| u.as_ref()?.cast::<IWbemClassObject>().ok())
                    .map(ClassObject)
                    .collect(),
            ),
            _ => Value::Other,
        };
        let _ = SafeArrayUnaccessData(array);
        value
    }
}

/// A property of a WMI object, as C#'s `obj[name]`.
pub fn get(object: &IWbemClassObject, name: &str) -> windows::core::Result<Value> {
    let mut variant = Variant::default();
    let mut cim = 0i32;
    let name = windows::core::HSTRING::from(name);
    // SAFETY: the out parameters live for the call; the VARIANT is freed by `Variant`.
    unsafe { object.Get(&name, 0, &mut variant.0, Some(&mut cim), None)? };
    Ok(variant.value(cim))
}

/// The object's own properties (not WMI's `__` ones), in WMI's order, with their CIM types.
pub fn properties(object: &IWbemClassObject) -> windows::core::Result<Vec<(String, i32, Value)>> {
    let mut found = Vec::new();
    // SAFETY: an enumeration of `object`, ended before return; each out parameter lives for its call.
    unsafe {
        object.BeginEnumeration(WBEM_FLAG_NONSYSTEM_ONLY.0)?;
        loop {
            let mut name = BSTR::new();
            let mut variant = Variant::default();
            let mut cim = 0i32;
            let mut flavor = 0i32;
            object.Next(0, &mut name, &mut variant.0, &mut cim, &mut flavor)?;
            if name.is_empty() {
                break; // WBEM_S_NO_MORE_DATA
            }
            let value = variant.value(cim);
            found.push((String::from_utf16_lossy(&name), cim, value));
        }
        let _ = object.EndEnumeration();
    }
    Ok(found)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn variants_hold_what_wmi_wants() {
        assert_eq!(Variant::u8(7).value(cim::UINT8), Value::Unsigned(7));
        assert_eq!(Variant::i4(-1).value(cim::UINT32), Value::Unsigned(u64::from(u32::MAX)));
        assert_eq!(Variant::i4(-1).value(cim::SINT32), Value::Signed(-1));
        assert_eq!(
            Variant::bstr("18446744073709551615").value(cim::UINT64),
            Value::Unsigned(u64::MAX)
        );
        assert_eq!(Variant::bstr("text").value(cim::STRING), Value::Text("text".into()));
        assert_eq!(
            Variant::bytes(&[1, 2, 3]).value(cim::UINT8 | cim::FLAG_ARRAY),
            Value::Bytes(vec![1, 2, 3])
        );
        assert_eq!(
            Variant::bytes(&[]).value(cim::UINT8 | cim::FLAG_ARRAY),
            Value::Bytes(vec![])
        );
        assert_eq!(Variant::default().value(0), Value::Null);
    }

    #[test]
    fn wmi_answers_a_query() {
        let services = connect(r"root\CIMV2").unwrap();
        let systems: Vec<_> = query(&services, "SELECT Manufacturer, Model FROM Win32_ComputerSystem")
            .unwrap()
            .collect::<windows::core::Result<_>>()
            .unwrap();
        assert_eq!(systems.len(), 1);
        assert!(matches!(get(&systems[0], "Model").unwrap(), Value::Text(_)));
        let names: Vec<String> = properties(&systems[0])
            .unwrap()
            .into_iter()
            .map(|(n, _, _)| n)
            .collect();
        assert!(names.contains(&"Manufacturer".to_owned()));
    }

    #[test]
    fn a_missing_class_is_an_error() {
        let services = connect(r"root\WMI").unwrap();
        let result: windows::core::Result<Vec<_>> =
            query(&services, "SELECT * FROM NoSuchClassHere").and_then(|objects| objects.collect());
        assert!(result.is_err());
    }
}
