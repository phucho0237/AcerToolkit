//! The service's end of a client's pipe, as C#'s `MessageSizeLimitStream` (Ipc/MessageSizeLimitStream.cs): everything
//! passes through as it is, but the bytes read are followed through the header-delimited framing (`Content-Length: N`,
//! a blank line, then N bytes), and a message announced as larger than the limit, or a header that never ends, fails the
//! read with `InvalidData`: the connection closes before anything buffers the message.

use std::io::{self, Read};

/// The most a message's headers may take, blank line included. StreamJsonRpc writes about 60 bytes.
pub const MAX_HEADER_BYTES: usize = 4096;

pub struct MessageSizeLimit<R> {
    inner: R,
    max_message_bytes: u64,
    header: Vec<u8>,
    body_left: u64,
}

impl<R: Read> MessageSizeLimit<R> {
    pub fn new(inner: R, max_message_bytes: u64) -> Self {
        Self {
            inner,
            max_message_bytes,
            header: Vec::with_capacity(MAX_HEADER_BYTES),
            body_left: 0,
        }
    }

    /// Moves through the framing over `data`, the bytes just read.
    fn follow(&mut self, mut data: &[u8]) -> io::Result<()> {
        while !data.is_empty() {
            if self.body_left > 0 {
                let body = self.body_left.min(data.len() as u64) as usize;
                self.body_left -= body as u64;
                data = &data[body..];
                continue;
            }
            if self.header.len() == MAX_HEADER_BYTES {
                return Err(invalid(format!(
                    "A message's headers are longer than {MAX_HEADER_BYTES} bytes."
                )));
            }
            self.header.push(data[0]);
            data = &data[1..];
            if self.header.ends_with(b"\r\n\r\n") {
                self.body_left = self.content_length()?;
                self.header.clear();
            }
        }
        Ok(())
    }

    fn content_length(&self) -> io::Result<u64> {
        let text = String::from_utf8_lossy(&self.header);
        for line in text.split("\r\n") {
            let Some((name, value)) = line.split_once(':') else {
                continue;
            };
            if !name.trim().eq_ignore_ascii_case("Content-Length") {
                continue;
            }
            // C#'s NumberStyles.None: digits only.
            let value = value.trim();
            let length = value
                .bytes()
                .all(|b| b.is_ascii_digit())
                .then(|| value.parse::<u64>().ok())
                .flatten()
                .ok_or_else(|| invalid("A message's Content-Length isn't a number.".into()))?;
            if length > self.max_message_bytes {
                return Err(invalid(format!(
                    "A message of {length} bytes is over the pipe's limit of {} bytes.",
                    self.max_message_bytes
                )));
            }
            return Ok(length);
        }
        Err(invalid("A message has no Content-Length.".into()))
    }
}

fn invalid(message: String) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message)
}

impl<R: Read> Read for MessageSizeLimit<R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let read = self.inner.read(buf)?;
        self.follow(&buf[..read])?;
        Ok(read)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn message(body: &str, headers: Option<&str>) -> Vec<u8> {
        let headers = headers.map_or_else(|| format!("Content-Length: {}\r\n\r\n", body.len()), str::to_owned);
        format!("{headers}{body}").into_bytes()
    }

    /// Reads `data` through the limit a few bytes at a time, so the framing spans reads.
    fn read_through(data: &[u8], limit: u64) -> io::Result<Vec<u8>> {
        let mut stream = MessageSizeLimit::new(data, limit);
        let mut read = Vec::new();
        let mut buffer = [0u8; 7];
        loop {
            let n = stream.read(&mut buffer)?;
            if n == 0 {
                return Ok(read);
            }
            read.extend_from_slice(&buffer[..n]);
        }
    }

    #[test]
    fn messages_up_to_the_limit_pass_through() {
        let data = [
            message(&"a".repeat(100), None),
            message(
                "{}",
                Some("Content-Type: application/json\r\ncontent-length:  2\r\n\r\n"),
            ),
            message("", None),
        ]
        .concat();
        assert_eq!(read_through(&data, 100).unwrap(), data);
    }

    #[test]
    fn a_message_over_the_limit_fails_the_read() {
        let data = [message("ok", None), message(&"a".repeat(101), None)].concat();
        let error = read_through(&data, 100).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::InvalidData);
        assert!(error.to_string().contains("101 bytes"), "{error}");
    }

    #[test]
    fn headers_without_a_length_fail_the_read() {
        for headers in [
            "Content-Type: application/json\r\n\r\n",
            "Content-Length: lots\r\n\r\n",
            "Content-Length: -5\r\n\r\n",
        ] {
            let error = read_through(&message("abc", Some(headers)), 100).unwrap_err();
            assert_eq!(error.kind(), io::ErrorKind::InvalidData, "{headers:?}");
        }
    }

    #[test]
    fn headers_that_never_end_fail_the_read() {
        let error = read_through("x".repeat(MAX_HEADER_BYTES + 1).as_bytes(), 100).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::InvalidData);
    }
}
