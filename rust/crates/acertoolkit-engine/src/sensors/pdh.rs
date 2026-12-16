//! Windows performance counters (the numbers Task Manager shows), read through PDH (C#'s `PdhQuery`).

use std::collections::HashMap;

use windows::Win32::System::Performance::{
    PDH_FMT, PDH_FMT_COUNTERVALUE, PDH_FMT_DOUBLE, PDH_HCOUNTER, PDH_HQUERY, PdhAddEnglishCounterW, PdhCloseQuery,
    PdhCollectQueryData, PdhGetFormattedCounterValue, PdhOpenQueryW,
};
use windows::core::{HSTRING, PCWSTR};

const PDH_FMT_NOCAP100: u32 = 0x0000_8000;

pub struct PdhQuery {
    query: Option<PDH_HQUERY>,
    counters: HashMap<String, PDH_HCOUNTER>,
}

// SAFETY: PDH handles may be used from any thread; the query is used by one at a time.
unsafe impl Send for PdhQuery {}

impl PdhQuery {
    pub fn new(paths: &[&str]) -> PdhQuery {
        let mut query = PDH_HQUERY::default();
        // SAFETY: the out parameter lives for the call.
        if unsafe { PdhOpenQueryW(PCWSTR::null(), 0, &mut query) } != 0 {
            return PdhQuery {
                query: None,
                counters: HashMap::new(),
            };
        }
        let mut counters = HashMap::new();
        for path in paths {
            let mut counter = PDH_HCOUNTER::default();
            // SAFETY: the path and the out parameter live for the call.
            if unsafe { PdhAddEnglishCounterW(query, &HSTRING::from(*path), 0, &mut counter) } == 0 {
                counters.insert((*path).to_owned(), counter);
            }
        }
        // SAFETY: an open query.
        unsafe { PdhCollectQueryData(query) };
        PdhQuery {
            query: Some(query),
            counters,
        }
    }

    pub fn collect(&mut self) {
        if let Some(query) = self.query {
            // SAFETY: an open query.
            unsafe { PdhCollectQueryData(query) };
        }
    }

    pub fn value(&self, path: &str) -> Option<f64> {
        let counter = *self.counters.get(path)?;
        let mut value = PDH_FMT_COUNTERVALUE::default();
        // SAFETY: the counter belongs to the open query; the value lives for the call.
        let status = unsafe {
            PdhGetFormattedCounterValue(counter, PDH_FMT(PDH_FMT_DOUBLE.0 | PDH_FMT_NOCAP100), None, &mut value)
        };
        // SAFETY: asked as a double, so the union holds one (and any bits are a double).
        (status == 0 && value.CStatus <= 1).then_some(unsafe { value.Anonymous.doubleValue })
    }
}

impl Drop for PdhQuery {
    fn drop(&mut self) {
        if let Some(query) = self.query.take() {
            // SAFETY: the query is open and not used after.
            unsafe { PdhCloseQuery(query) };
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_cpu_counters_read() {
        let path = r"\Processor Information(_Total)\% Processor Utility";
        let mut pdh = PdhQuery::new(&[path, r"\No such\counter"]);
        std::thread::sleep(std::time::Duration::from_millis(200));
        pdh.collect();
        let value = pdh.value(path).expect("Processor Utility");
        assert!(value >= 0.0);
        assert_eq!(pdh.value(r"\No such\counter"), None);
    }
}
