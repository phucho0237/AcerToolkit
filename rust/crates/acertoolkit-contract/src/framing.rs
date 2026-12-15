//! The framing of messages on the pipe, as StreamJsonRpc's `HeaderDelimitedMessageHandler` writes and reads it for the
//! C# service: headers, each `Name: value` and `\r\n`, a blank line, then the body, `Content-Length` bytes of UTF-8 JSON.
//! The C# service writes only `Content-Length`; a `Content-Type` is read only for its charset, which must be UTF-8.
//!
//! The headers are read as [`crate::limit::MessageSizeLimit`] follows them (the service reads through it): at most
//! [`MAX_HEADER_BYTES`], `Content-Length` in digits only.

use std::io::{self, BufRead, Read, Write};

pub use crate::limit::MAX_HEADER_BYTES;

fn invalid(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message.into())
}

/// Reads one message's body. `Ok(None)` when the stream ends between messages; a stream that ends inside one is
/// `UnexpectedEof`. A message larger than `max_bytes`, or headers that don't frame one, are `InvalidData`.
pub fn read_message(reader: &mut impl BufRead, max_bytes: u64) -> io::Result<Option<Vec<u8>>> {
    let mut header = Vec::with_capacity(128);
    loop {
        let available = reader.fill_buf()?;
        if available.is_empty() {
            return if header.is_empty() {
                Ok(None)
            } else {
                Err(io::ErrorKind::UnexpectedEof.into())
            };
        }
        // One byte at a time up to the blank line, so the body stays in the reader.
        let mut used = 0;
        let mut done = false;
        for &byte in available {
            used += 1;
            header.push(byte);
            if header.ends_with(b"\r\n\r\n") {
                done = true;
                break;
            }
            if header.len() >= MAX_HEADER_BYTES {
                break;
            }
        }
        reader.consume(used);
        if done {
            break;
        }
        if header.len() >= MAX_HEADER_BYTES {
            return Err(invalid(format!(
                "A message's headers are longer than {MAX_HEADER_BYTES} bytes."
            )));
        }
    }

    let length = content_length(&header, max_bytes)?;
    let mut body = Vec::with_capacity(length.min(64 * 1024) as usize);
    reader.by_ref().take(length).read_to_end(&mut body)?;
    if body.len() as u64 != length {
        return Err(io::ErrorKind::UnexpectedEof.into());
    }
    Ok(Some(body))
}

/// The body's length, from headers that end in the blank line.
fn content_length(header: &[u8], max_bytes: u64) -> io::Result<u64> {
    let text = std::str::from_utf8(header).map_err(|_| invalid("A message's headers aren't text."))?;
    let mut length = None;
    for line in text.trim_end_matches("\r\n").split("\r\n") {
        let (name, value) = line
            .split_once(':')
            .ok_or_else(|| invalid(format!("A message header has no value: {line:?}.")))?;
        let value = value.trim();
        if name.trim().eq_ignore_ascii_case("Content-Length") {
            // C#'s NumberStyles.None: digits only.
            let parsed = value
                .bytes()
                .all(|b| b.is_ascii_digit())
                .then(|| value.parse::<u64>().ok())
                .flatten()
                .ok_or_else(|| invalid("A message's Content-Length isn't a number."))?;
            length = Some(parsed);
        } else if name.trim().eq_ignore_ascii_case("Content-Type") {
            let charset = value
                .split(';')
                .skip(1)
                .filter_map(|p| p.split_once('='))
                .find(|(key, _)| key.trim().eq_ignore_ascii_case("charset"))
                .map(|(_, v)| v.trim().trim_matches('"'));
            if let Some(charset) = charset
                && !charset.eq_ignore_ascii_case("utf-8")
            {
                return Err(invalid(format!("A message's charset is {charset}, not utf-8.")));
            }
        }
    }
    let length = length.ok_or_else(|| invalid("A message has no Content-Length."))?;
    if length > max_bytes {
        return Err(invalid(format!(
            "A message of {length} bytes is over the pipe's limit of {max_bytes} bytes."
        )));
    }
    Ok(length)
}

/// Writes one message as the C# service does: `Content-Length: N\r\n\r\n`, then the body. Header and body go out in one
/// write, so writers sharing a lock never interleave.
pub fn write_message(writer: &mut impl Write, body: &[u8]) -> io::Result<()> {
    let mut message = format!("Content-Length: {}\r\n\r\n", body.len()).into_bytes();
    message.extend_from_slice(body);
    writer.write_all(&message)?;
    writer.flush()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A reader that hands out `chunk` bytes at a time, so headers and bodies span reads.
    struct Trickle<'a> {
        data: &'a [u8],
        chunk: usize,
    }

    impl Read for Trickle<'_> {
        fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
            let n = self.chunk.min(buf.len()).min(self.data.len());
            buf[..n].copy_from_slice(&self.data[..n]);
            self.data = &self.data[n..];
            Ok(n)
        }
    }

    fn reader(data: &[u8], chunk: usize) -> io::BufReader<Trickle<'_>> {
        io::BufReader::with_capacity(chunk, Trickle { data, chunk })
    }

    #[test]
    fn messages_are_read_back_as_written_whatever_the_reads() {
        let mut stream = Vec::new();
        write_message(&mut stream, br#"{"id":1}"#).unwrap();
        write_message(&mut stream, b"").unwrap();
        write_message(&mut stream, "{\"t\":\"\u{e9}\"}".as_bytes()).unwrap();
        assert!(stream.starts_with(b"Content-Length: 8\r\n\r\n{\"id\":1}"));
        for chunk in [1, 3, 7, 64] {
            let mut r = reader(&stream, chunk);
            assert_eq!(read_message(&mut r, 100).unwrap().unwrap(), br#"{"id":1}"#);
            assert_eq!(read_message(&mut r, 100).unwrap().unwrap(), b"");
            assert_eq!(
                read_message(&mut r, 100).unwrap().unwrap(),
                "{\"t\":\"\u{e9}\"}".as_bytes()
            );
            assert!(read_message(&mut r, 100).unwrap().is_none());
        }
    }

    #[test]
    fn other_headers_are_read_past() {
        let data = b"content-length: 2\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n{}";
        assert_eq!(read_message(&mut reader(data, 5), 10).unwrap().unwrap(), b"{}");
    }

    #[test]
    fn what_cant_be_framed_fails() {
        let fails = |data: &[u8], kind: io::ErrorKind| {
            let error = read_message(&mut reader(data, 4), 10).unwrap_err();
            assert_eq!(error.kind(), kind, "{:?}: {error}", String::from_utf8_lossy(data));
        };
        fails(b"Content-Length: 11\r\n\r\n{}", io::ErrorKind::InvalidData); // over the limit
        fails(b"Content-Length: +2\r\n\r\n{}", io::ErrorKind::InvalidData);
        fails(b"Content-Type: text/plain\r\n\r\n{}", io::ErrorKind::InvalidData); // no length
        fails(
            b"Content-Length: 2\r\nContent-Type: a; charset=utf-16\r\n\r\n{}",
            io::ErrorKind::InvalidData,
        );
        fails(b"Content-Length 2\r\n\r\n{}", io::ErrorKind::InvalidData);
        fails(b"Content-Length: 4\r\n\r\n{}", io::ErrorKind::UnexpectedEof);
        fails(b"Content-Length: 2\r\n", io::ErrorKind::UnexpectedEof);
        let endless = vec![b'x'; MAX_HEADER_BYTES + 10];
        fails(&endless, io::ErrorKind::InvalidData);
    }
}
