// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later: its wire_enum! macro, which
// OpenSense keeps to itself, here also keeping the numbers C# reads without a name.
//! How values look in JSON, as System.Text.Json writes and reads them for the C# service (`JsonStringEnumConverter`,
//! default options): enums by name, `double` without `.0`, strings escaped as its default encoder escapes them.
//!
//! Reading follows C# where it is lenient and the service then puts things right (`MachineSettings.Normalize`): an enum
//! may come as a number no name has (kept as [`Defined::Undefined`], or replaced at once by what `Normalize` would make
//! of it), and a list or an object may be null. The `lenient` helpers do that, field by field.

use std::fmt;
use std::io;

use serde::de::{self, DeserializeOwned};
use serde::{Deserialize, Deserializer, Serialize, Serializer};

pub use opensense_contract::wire::{DateTimeOffset, Guid, base64_bytes, base64_bytes_opt};

/// An enum stored by name, as .NET's `JsonStringEnumConverter` writes it.
pub trait WireEnum: Copy + Sized + 'static {
    /// The C# type's name, for messages.
    const TYPE_NAME: &'static str;
    /// The numbers the C# type's underlying type holds (`byte` or `int`): any other fails to read, as in C#.
    const RANGE: (i64, i64);

    fn from_name(name: &str) -> Option<Self>;
    fn from_number(number: i64) -> Option<Self>;
    fn number(self) -> i64;
    fn name(self) -> &'static str;
}

/// Declares an enum stored by name. Its variants take the C# values; `: u8` or `: i32` is the C# underlying type.
macro_rules! wire_enum {
    (
        $(#[$meta:meta])*
        $vis:vis enum $name:ident : $repr:ident {
            $( $(#[$vmeta:meta])* $variant:ident = $value:expr ),* $(,)?
        }
    ) => {
        $(#[$meta])*
        #[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
        $vis enum $name {
            $( $(#[$vmeta])* $variant = $value ),*
        }

        impl $name {
            /// Every value, in declaration order.
            pub const ALL: &'static [$name] = &[$($name::$variant),*];
        }

        impl $crate::wire::WireEnum for $name {
            const TYPE_NAME: &'static str = stringify!($name);
            const RANGE: (i64, i64) = ($repr::MIN as i64, $repr::MAX as i64);

            fn from_name(name: &str) -> Option<Self> {
                Self::ALL.iter().copied().find(|v| v.name().eq_ignore_ascii_case(name))
            }

            fn from_number(number: i64) -> Option<Self> {
                Self::ALL.iter().copied().find(|v| *v as i64 == number)
            }

            fn number(self) -> i64 {
                self as i64
            }

            fn name(self) -> &'static str {
                match self {
                    $($name::$variant => stringify!($variant)),*
                }
            }
        }

        impl ::std::fmt::Display for $name {
            fn fmt(&self, f: &mut ::std::fmt::Formatter<'_>) -> ::std::fmt::Result {
                f.write_str($crate::wire::WireEnum::name(*self))
            }
        }

        impl ::serde::Serialize for $name {
            fn serialize<S: ::serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                serializer.serialize_str($crate::wire::WireEnum::name(*self))
            }
        }

        impl<'de> ::serde::Deserialize<'de> for $name {
            fn deserialize<D: ::serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
                $crate::wire::Defined::<$name>::deserialize(deserializer)?.known().map_err(|n| {
                    <D::Error as ::serde::de::Error>::custom(format!("{n} is not a {}", stringify!($name)))
                })
            }
        }
    };
}
pub(crate) use wire_enum;

/// An enum value as C# reads it: one with a name, or a number without one (C# keeps `(FanMode)99`, and the service
/// then ignores or replaces it). Written back as C# writes it: the name, or the number.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Defined<T> {
    Is(T),
    Undefined(i64),
}

impl<T: WireEnum> Defined<T> {
    /// The value, or the number that has no name.
    pub fn known(self) -> Result<T, i64> {
        match self {
            Defined::Is(value) => Ok(value),
            Defined::Undefined(number) => Err(number),
        }
    }

    pub fn number(self) -> i64 {
        match self {
            Defined::Is(value) => value.number(),
            Defined::Undefined(number) => number,
        }
    }

    fn from_number<E: de::Error>(number: i64) -> Result<Self, E> {
        if number < T::RANGE.0 || number > T::RANGE.1 {
            return Err(E::custom(format!("{number} is out of range for {}", T::TYPE_NAME)));
        }
        Ok(T::from_number(number).map_or(Defined::Undefined(number), Defined::Is))
    }
}

impl<T: WireEnum> From<T> for Defined<T> {
    fn from(value: T) -> Self {
        Defined::Is(value)
    }
}

impl<T: WireEnum> fmt::Display for Defined<T> {
    /// As C#'s `ToString()`: the name, or the number.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Defined::Is(value) => f.write_str(value.name()),
            Defined::Undefined(number) => write!(f, "{number}"),
        }
    }
}

impl<T: WireEnum> Serialize for Defined<T> {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        match self {
            Defined::Is(value) => serializer.serialize_str(value.name()),
            Defined::Undefined(number) => serializer.serialize_i64(*number),
        }
    }
}

impl<'de, T: WireEnum> Deserialize<'de> for Defined<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Visitor<T>(std::marker::PhantomData<T>);

        impl<T: WireEnum> de::Visitor<'_> for Visitor<T> {
            type Value = Defined<T>;

            fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                write!(f, "a {} name or number", T::TYPE_NAME)
            }

            /// A name in any case, or a number written as text (as `Enum.TryParse` takes it).
            fn visit_str<E: de::Error>(self, v: &str) -> Result<Self::Value, E> {
                let text = v.trim();
                if let Some(value) = T::from_name(text) {
                    return Ok(Defined::Is(value));
                }
                match text.parse::<i64>() {
                    Ok(number) => Defined::from_number(number),
                    Err(_) => Err(E::custom(format!("{v:?} is not a {}", T::TYPE_NAME))),
                }
            }

            fn visit_i64<E: de::Error>(self, v: i64) -> Result<Self::Value, E> {
                Defined::from_number(v)
            }

            fn visit_u64<E: de::Error>(self, v: u64) -> Result<Self::Value, E> {
                Defined::from_number(i64::try_from(v).map_err(|_| E::custom(format!("{v} is out of range")))?)
            }
        }

        deserializer.deserialize_any(Visitor(std::marker::PhantomData))
    }
}

/// `double` and `double?` as System.Text.Json writes them: a whole number without `.0` (`48`, not `48.0`).
pub mod dotnet_double {
    use super::*;

    pub fn serialize<S: Serializer>(value: &f64, serializer: S) -> Result<S::Ok, S::Error> {
        if value.is_finite() && value.fract() == 0.0 && value.abs() < 1e15 {
            // Exactly representable: the conversion is lossless.
            serializer.serialize_i64(*value as i64)
        } else {
            serializer.serialize_f64(*value)
        }
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<f64, D::Error> {
        f64::deserialize(deserializer)
    }

    pub mod option {
        use super::*;

        pub fn serialize<S: Serializer>(value: &Option<f64>, serializer: S) -> Result<S::Ok, S::Error> {
            match value {
                Some(v) => super::serialize(v, serializer),
                None => serializer.serialize_none(),
            }
        }

        pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Option<f64>, D::Error> {
            Option::<f64>::deserialize(deserializer)
        }
    }
}

/// Reading what C# reads and its `Normalize` then puts right, so the result is what C# ends up with.
pub mod lenient {
    use super::*;

    /// A reference type C# may read as null: its default (what `Normalize` puts in its place).
    pub fn null_as_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
    where
        D: Deserializer<'de>,
        T: Deserialize<'de> + Default,
    {
        Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
    }

    /// A string C# may read as null: empty (which `Normalize` then treats as C# treats null).
    pub fn null_as_empty<'de, D: Deserializer<'de>>(deserializer: D) -> Result<String, D::Error> {
        Ok(Option::<String>::deserialize(deserializer)?.unwrap_or_default())
    }

    /// An enum `Normalize` puts back to its default when it has no name.
    pub fn undefined_as_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
    where
        D: Deserializer<'de>,
        T: WireEnum + Default,
    {
        Ok(Defined::<T>::deserialize(deserializer)?.known().unwrap_or_default())
    }

    /// A nullable enum `Normalize` sets to null when it has no name.
    pub fn undefined_as_none<'de, D, T>(deserializer: D) -> Result<Option<T>, D::Error>
    where
        D: Deserializer<'de>,
        T: WireEnum,
    {
        Ok(Option::<Defined<T>>::deserialize(deserializer)?.and_then(|v| v.known().ok()))
    }

    /// A list whose null items `Normalize` drops (and null itself: empty).
    pub fn without_nulls<'de, D, T>(deserializer: D) -> Result<Vec<T>, D::Error>
    where
        D: Deserializer<'de>,
        T: Deserialize<'de>,
    {
        Ok(Option::<Vec<Option<T>>>::deserialize(deserializer)?
            .unwrap_or_default()
            .into_iter()
            .flatten()
            .collect())
    }

    /// A list of strings whose null items `Normalize` treats as empty (and null itself: empty).
    pub fn strings<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<String>, D::Error> {
        Ok(Option::<Vec<Option<String>>>::deserialize(deserializer)?
            .unwrap_or_default()
            .into_iter()
            .map(Option::unwrap_or_default)
            .collect())
    }
}

/// A `Dictionary<TEnum, TValue>`: an object keyed by the enum's names, in the order C# added them. Keys with no name and
/// null values are dropped on reading, as `Normalize` drops them; null reads as empty.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct EnumMap<K, V>(pub Vec<(K, V)>);

impl<K, V> Default for EnumMap<K, V> {
    fn default() -> Self {
        Self(Vec::new())
    }
}

impl<K: WireEnum + PartialEq, V> EnumMap<K, V> {
    pub fn get(&self, key: K) -> Option<&V> {
        self.0.iter().find(|(k, _)| *k == key).map(|(_, v)| v)
    }

    /// Sets `key`, in its place if it is there (as C#'s indexer does), else at the end.
    pub fn insert(&mut self, key: K, value: V) {
        match self.0.iter_mut().find(|(k, _)| *k == key) {
            Some(entry) => entry.1 = value,
            None => self.0.push((key, value)),
        }
    }

    pub fn len(&self) -> usize {
        self.0.len()
    }

    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }
}

impl<K: WireEnum, V: Serialize> Serialize for EnumMap<K, V> {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.collect_map(self.0.iter().map(|(k, v)| (k.name(), v)))
    }
}

impl<'de, K: WireEnum + PartialEq, V: DeserializeOwned> Deserialize<'de> for EnumMap<K, V> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let Some(object) = Option::<serde_json::Map<String, serde_json::Value>>::deserialize(deserializer)? else {
            return Ok(Self::default());
        };
        let mut map = Self::default();
        for (key, value) in object {
            let key = Defined::<K>::deserialize(serde_json::Value::String(key)).map_err(de::Error::custom)?;
            let value = Option::<V>::deserialize(value).map_err(de::Error::custom)?;
            if let (Ok(key), Some(value)) = (key.known(), value) {
                map.insert(key, value);
            }
        }
        Ok(map)
    }
}

/// Writes `value` as System.Text.Json does with its default encoder: compact, or indented by two spaces with `\r\n`
/// (`WriteIndented`, on Windows); everything outside printable ASCII, and `"&'+<>\``, as `\uXXXX`.
pub fn to_vec<T: Serialize + ?Sized>(value: &T, indented: bool) -> serde_json::Result<Vec<u8>> {
    let mut out = Vec::new();
    let mut serializer = serde_json::Serializer::with_formatter(&mut out, DotnetFormatter::new(indented));
    value.serialize(&mut serializer)?;
    Ok(out)
}

/// System.Text.Json's layout, on top of serde_json's compact or pretty one.
struct DotnetFormatter {
    indented: bool,
    pretty: serde_json::ser::PrettyFormatter<'static>,
}

impl DotnetFormatter {
    fn new(indented: bool) -> Self {
        Self {
            indented,
            pretty: serde_json::ser::PrettyFormatter::with_indent(b"  "),
        }
    }
}

/// Writes what `pretty` writes, with `\r\n` for its line breaks (it writes no other `\n`: one in a string is escaped).
struct Crlf<'a, W: io::Write + ?Sized>(&'a mut W);

impl<W: io::Write + ?Sized> io::Write for Crlf<'_, W> {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        for (i, part) in buf.split(|b| *b == b'\n').enumerate() {
            if i > 0 {
                self.0.write_all(b"\r\n")?;
            }
            self.0.write_all(part)?;
        }
        Ok(buf.len())
    }

    fn flush(&mut self) -> io::Result<()> {
        self.0.flush()
    }
}

macro_rules! layout {
    ($($method:ident $(($arg:ident: $ty:ty))?),* $(,)?) => {
        $(
            fn $method<W: ?Sized + io::Write>(&mut self, writer: &mut W $(, $arg: $ty)?) -> io::Result<()> {
                if self.indented {
                    serde_json::ser::Formatter::$method(&mut self.pretty, &mut Crlf(writer) $(, $arg)?)
                } else {
                    serde_json::ser::Formatter::$method(&mut serde_json::ser::CompactFormatter, writer $(, $arg)?)
                }
            }
        )*
    };
}

impl serde_json::ser::Formatter for DotnetFormatter {
    layout! {
        begin_array,
        end_array,
        begin_array_value(first: bool),
        end_array_value,
        begin_object,
        end_object,
        begin_object_key(first: bool),
        end_object_key,
        begin_object_value,
        end_object_value,
    }

    fn write_string_fragment<W: ?Sized + io::Write>(&mut self, writer: &mut W, fragment: &str) -> io::Result<()> {
        let mut start = 0;
        for (at, c) in fragment.char_indices() {
            if is_safe(c) {
                continue;
            }
            writer.write_all(&fragment.as_bytes()[start..at])?;
            let mut units = [0u16; 2];
            for unit in c.encode_utf16(&mut units) {
                write!(writer, "\\u{unit:04X}")?;
            }
            start = at + c.len_utf8();
        }
        writer.write_all(&fragment.as_bytes()[start..])
    }

    fn write_char_escape<W: ?Sized + io::Write>(
        &mut self,
        writer: &mut W,
        escape: serde_json::ser::CharEscape,
    ) -> io::Result<()> {
        use serde_json::ser::CharEscape;
        let text: &[u8] = match escape {
            CharEscape::Quote => b"\\u0022",
            CharEscape::ReverseSolidus => b"\\\\",
            CharEscape::Backspace => b"\\b",
            CharEscape::FormFeed => b"\\f",
            CharEscape::LineFeed => b"\\n",
            CharEscape::CarriageReturn => b"\\r",
            CharEscape::Tab => b"\\t",
            CharEscape::Solidus => b"/",
            CharEscape::AsciiControl(byte) => return write!(writer, "\\u{byte:04X}"),
        };
        writer.write_all(text)
    }
}

/// What `JavaScriptEncoder.Default` writes as it is: printable ASCII but the HTML-sensitive characters.
fn is_safe(c: char) -> bool {
    matches!(c, ' '..='~') && !matches!(c, '"' | '&' | '\'' | '+' | '<' | '>' | '\\' | '`')
}

/// A new random GUID (C#'s `Guid.NewGuid()`).
pub fn new_guid() -> Guid {
    // SAFETY: CoCreateGuid only fills the GUID it returns.
    match unsafe { windows::Win32::System::Com::CoCreateGuid() } {
        Ok(g) => Guid::from_fields(g.data1, g.data2, g.data3, g.data4),
        // It doesn't fail in practice; a time-based id still tells rules apart.
        Err(_) => Guid(
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map_or(0, |d| d.as_nanos()),
        ),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    wire_enum! {
        #[derive(Default)]
        enum Mode: u8 {
            #[default]
            Quiet = 0,
            Turbo = 5,
        }
    }

    #[test]
    fn enums_read_names_in_any_case_and_keep_numbers_without_one() {
        let read = |json: &str| serde_json::from_str::<Defined<Mode>>(json);
        assert_eq!(read("\"turbo\"").unwrap(), Defined::Is(Mode::Turbo));
        assert_eq!(read("5").unwrap(), Defined::Is(Mode::Turbo));
        assert_eq!(read("\" 7 \"").unwrap(), Defined::Undefined(7));
        assert_eq!(read("7").unwrap(), Defined::Undefined(7));
        assert!(read("\"Warp\"").is_err());
        assert!(read("300").is_err(), "a byte can't hold it");
        assert_eq!(serde_json::to_string(&Defined::<Mode>::Undefined(7)).unwrap(), "7");
        assert!(serde_json::from_str::<Mode>("7").is_err());
    }

    #[test]
    fn strings_are_escaped_as_dotnet_escapes_them() {
        let text = "a\"b\\c\n<&>'+`é😀\u{1}";
        let written = String::from_utf8(to_vec(text, false).unwrap()).unwrap();
        // \uXXXX, built here so no escape sits in the source.
        let u = |hex: &str| format!("{}u{hex}", '\\');
        let expected = format!(
            "\"a{}b\\\\c\\n{}{}{}{}{}{}{}{}{}{}\"",
            u("0022"),
            u("003C"),
            u("0026"),
            u("003E"),
            u("0027"),
            u("002B"),
            u("0060"),
            u("00E9"),
            u("D83D"),
            u("DE00"),
            u("0001")
        );
        assert_eq!(written, expected);
        assert_eq!(serde_json::from_str::<String>(&written).unwrap(), text);
    }

    #[test]
    fn indented_json_has_crlf_and_two_spaces() {
        let value = serde_json::json!({ "A": [1, {}], "B": [] });
        let written = String::from_utf8(to_vec(&value, true).unwrap()).unwrap();
        assert_eq!(
            written,
            "{\r\n  \"A\": [\r\n    1,\r\n    {}\r\n  ],\r\n  \"B\": []\r\n}"
        );
    }

    #[test]
    fn whole_doubles_are_written_without_a_fraction() {
        #[derive(Serialize)]
        struct T {
            #[serde(with = "dotnet_double")]
            a: f64,
            #[serde(with = "dotnet_double::option")]
            b: Option<f64>,
            #[serde(with = "dotnet_double")]
            c: f64,
        }
        let json = serde_json::to_string(&T {
            a: 48.0,
            b: Some(-100.0),
            c: 41.25,
        })
        .unwrap();
        assert_eq!(json, r#"{"a":48,"b":-100,"c":41.25}"#);
    }
}
