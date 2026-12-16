//! A firmware for tests, as the C# tests' `FakeTransport`: it remembers every call, and answers each from a
//! [`Model`]. With no model it takes every integer call (status 0) unless told to refuse the method, as C#'s does.
//! [`FakeTransport::failing`] makes every call fail as WMI does when it has gone away, and counts the failures.
//!
//! It is cloned: the clones share the calls and the firmware, so a test keeps one while the device owns another.

use std::collections::HashSet;
use std::sync::{Arc, Mutex, MutexGuard};

use super::wmi::{Argument, ArrayResult, Outputs, Transport, WmiError, WmiResult};

/// What a call passed.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Input {
    ClassAvailable,
    Int(u64),
    Array(Option<Vec<u8>>),
    Named(Vec<Argument>),
}

/// A call the fake took.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Call {
    pub class: String,
    pub method: String,
    pub input: Input,
}

/// What a model answers.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Answer {
    Present(bool),
    Int(u64),
    Array(ArrayResult),
    Named(Outputs),
}

/// A firmware: answers calls, or `None` for what it doesn't know (then the fake's default answer is given).
pub trait Model: Send {
    fn answer(&mut self, call: &Call) -> Option<WmiResult<Answer>>;
}

#[derive(Default)]
pub struct FakeState {
    pub calls: Vec<Call>,
    /// Methods answered with status 1 (refused).
    pub refused: HashSet<String>,
    /// Every call fails as when WMI is gone, and counts.
    pub failing: bool,
    /// Every call is refused as for a user who isn't an administrator.
    pub access_denied: bool,
    pub failures: u32,
    /// Times the engine reset the transport.
    pub resets: u32,
    pub model: Option<Box<dyn Model>>,
}

/// A fake firmware; clones share it.
#[derive(Clone, Default)]
pub struct FakeTransport(Arc<Mutex<FakeState>>);

impl FakeTransport {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn with_model(model: impl Model + 'static) -> Self {
        let fake = Self::new();
        fake.state().model = Some(Box::new(model));
        fake
    }

    pub fn state(&self) -> MutexGuard<'_, FakeState> {
        self.0.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// The calls so far.
    pub fn calls(&self) -> Vec<Call> {
        self.state().calls.clone()
    }

    pub fn clear_calls(&self) {
        self.state().calls.clear();
    }

    /// The integer inputs `method` was called with.
    pub fn inputs(&self, method: &str) -> Vec<u64> {
        self.state()
            .calls
            .iter()
            .filter(|c| c.method == method)
            .filter_map(|c| match c.input {
                Input::Int(input) => Some(input),
                _ => None,
            })
            .collect()
    }

    /// The byte arrays `method` was called with.
    pub fn arrays(&self, method: &str) -> Vec<Vec<u8>> {
        self.state()
            .calls
            .iter()
            .filter(|c| c.method == method)
            .filter_map(|c| match &c.input {
                Input::Array(Some(bytes)) => Some(bytes.clone()),
                _ => None,
            })
            .collect()
    }

    /// The methods called, in order.
    pub fn methods(&self) -> Vec<String> {
        self.state()
            .calls
            .iter()
            .filter(|c| c.input != Input::ClassAvailable)
            .map(|c| c.method.clone())
            .collect()
    }

    pub fn refuse(&self, method: &str) {
        self.state().refused.insert(method.to_owned());
    }

    pub fn set_failing(&self, failing: bool) {
        self.state().failing = failing;
    }

    pub fn set_access_denied(&self, denied: bool) {
        self.state().access_denied = denied;
    }

    fn take(&self, class: &str, method: &str, input: Input) -> WmiResult<Option<Answer>> {
        let mut state = self.state();
        let call = Call {
            class: class.to_owned(),
            method: method.to_owned(),
            input,
        };
        state.calls.push(call.clone());
        if state.access_denied {
            state.failures += 1;
            return Err(WmiError::AccessDenied);
        }
        if state.failing {
            state.failures += 1;
            return Err(WmiError::Failed(format!("{class}.{method} failed: 0x800706BA")));
        }
        let answer = match state.model.as_mut().and_then(|m| m.answer(&call)) {
            Some(Ok(answer)) => Some(answer),
            Some(Err(error)) => return Err(error),
            None => None,
        };
        state.failures = 0;
        if state.refused.contains(method) {
            return Ok(Some(match answer {
                Some(Answer::Array(_)) | None if matches!(call.input, Input::Array(_)) => {
                    Answer::Array(ArrayResult { status: 1, data: None })
                }
                _ => Answer::Int(1),
            }));
        }
        Ok(answer)
    }
}

fn unexpected(answer: Answer) -> WmiError {
    WmiError::Failed(format!("The model answered {answer:?}."))
}

impl Transport for FakeTransport {
    fn is_class_available(&mut self, class: &str) -> WmiResult<bool> {
        match self.take(class, "", Input::ClassAvailable)? {
            None => Ok(true),
            Some(Answer::Present(present)) => Ok(present),
            Some(other) => Err(unexpected(other)),
        }
    }

    fn invoke(&mut self, class: &str, method: &str, input: u64) -> WmiResult<u64> {
        match self.take(class, method, Input::Int(input))? {
            None => Ok(0),
            Some(Answer::Int(output)) => Ok(output),
            Some(other) => Err(unexpected(other)),
        }
    }

    fn invoke_array(&mut self, class: &str, method: &str, input: Option<&[u8]>) -> WmiResult<ArrayResult> {
        match self.take(class, method, Input::Array(input.map(<[u8]>::to_vec)))? {
            None => Err(WmiError::Failed("Not in the fake.".into())),
            Some(Answer::Array(result)) => Ok(result),
            Some(other) => Err(unexpected(other)),
        }
    }

    fn invoke_named(&mut self, class: &str, method: &str, inputs: &[Argument]) -> WmiResult<Outputs> {
        match self.take(class, method, Input::Named(inputs.to_vec()))? {
            None => Err(WmiError::Failed("Not in the fake.".into())),
            Some(Answer::Named(outputs)) => Ok(outputs),
            Some(other) => Err(unexpected(other)),
        }
    }

    fn consecutive_failures(&self) -> u32 {
        self.state().failures
    }

    fn reset(&mut self) {
        let mut state = self.state();
        state.failures = 0;
        state.resets += 1;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn it_takes_integer_calls_and_remembers_them() {
        let fake = FakeTransport::new();
        let mut transport = fake.clone();
        assert_eq!(transport.invoke("C", "Set", 5), Ok(0));
        fake.refuse("Set");
        assert_eq!(transport.invoke("C", "Set", 6), Ok(1));
        assert_eq!(fake.inputs("Set"), vec![5, 6]);
        assert!(transport.invoke_array("C", "Get", None).is_err());
    }

    #[test]
    fn failing_calls_are_counted_until_one_works_or_a_reset() {
        let fake = FakeTransport::new();
        let mut transport = fake.clone();
        fake.set_failing(true);
        assert!(transport.invoke("C", "M", 0).is_err());
        assert!(transport.invoke("C", "M", 0).is_err());
        assert_eq!(transport.consecutive_failures(), 2);
        transport.reset();
        assert_eq!(transport.consecutive_failures(), 0);
        assert!(transport.invoke("C", "M", 0).is_err());
        fake.set_failing(false);
        assert!(transport.invoke("C", "M", 0).is_ok());
        assert_eq!(transport.consecutive_failures(), 0);
        assert_eq!(fake.state().resets, 1);
    }
}
