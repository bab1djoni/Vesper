use crate::{browse, release_feed};
use std::io::{self, Read, Write};

// A page can contain multi-line JSON documents. Lengths count bytes, excluding the operation.
pub(super) fn run(mut input: impl Read, mut output: impl Write) -> io::Result<()> {
    let mut op = [0];
    while input.read(&mut op)? != 0 {
        let limit = match op[0] {
            b'B' => browse::LIMIT,
            b'M' | b'T' | b'A' => release_feed::MAX_BYTES,
            _ => return Err(io::ErrorKind::InvalidData.into()),
        };
        let mut size = [0; 4];
        input.read_exact(&mut size)?;
        let len = u32::from_be_bytes(size) as usize;
        if len > limit {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut body = vec![0; len];
        input.read_exact(&mut body)?;
        let reply = if op[0] == b'B' {
            browse::reply(&body).unwrap_or_default()
        } else {
            let series = match op[0] {
                b'T' => Some(true),
                b'M' => Some(false),
                _ => None,
            };
            release_feed::reply(body, series).unwrap_or_default()
        };
        output.write_all(&(reply.len() as u32).to_be_bytes())?;
        output.write_all(&reply)?;
        output.flush()?;
    }
    Ok(())
}
