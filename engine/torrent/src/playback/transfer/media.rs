//! Validate every segment before publishing or handing it to the native remuxer.
use super::Result;

fn short(d: &[u8], pos: usize) -> Result<u16> {
    let b = d.get(pos..pos + 2).ok_or("ts")?;
    Ok(u16::from_be_bytes([b[0], b[1]]))
}

// Keep only the unfinished packet between network reads.
#[derive(Default)]
pub(super) struct Transport {
    tail: Vec<u8>,
    pmt: Option<u16>,
    video: Option<(u16, u8)>,
    audio: Option<u16>,
    has_video: bool,
    has_audio: bool,
}

impl Transport {
    pub fn feed(&mut self, mut data: &[u8]) -> Result<()> {
        if !self.tail.is_empty() {
            let count = data.len().min(188 - self.tail.len());
            self.tail.extend_from_slice(&data[..count]);
            if self.tail.len() < 188 {
                return Ok(());
            }
            let packet = std::mem::take(&mut self.tail);
            self.packet(&packet)?;
            data = &data[count..];
        }
        let mut packets = data.chunks_exact(188);
        for packet in &mut packets {
            self.packet(packet)?
        }
        self.tail.extend_from_slice(packets.remainder());
        Ok(())
    }

    fn packet(&mut self, p: &[u8]) -> Result<()> {
        if p[0] != 0x47 || p[1] & 0x80 != 0 || p[3] & 0xc0 != 0 || p[3] & 0x30 == 0 {
            return Err("ts");
        }
        let offset = if p[3] & 0x20 != 0 {
            5 + usize::from(p[4])
        } else {
            4
        };
        let payload = p.get(offset..).ok_or("ts")?;
        if p[3] & 0x10 == 0 || p[1] & 0x40 == 0 {
            return Ok(());
        }
        let pid = short(p, 1)? & 0x1fff;
        if pid == 0 || self.pmt == Some(pid) {
            let start = usize::from(*payload.first().ok_or("ts")?) + 1;
            let table = payload.get(start..).ok_or("ts")?;
            let n = usize::from(short(table, 1)? & 0xfff);
            if n < 9 || table.len() < 3 + n || table[1] & 0x80 == 0 {
                return Err("ts");
            }
            let body = &table[..n - 1]; // 3-byte header, 4-byte CRC
            if pid == 0 {
                if body[0] != 0 || !(body.len() - 8).is_multiple_of(4) {
                    return Err("ts");
                }
                for program in body[8..].chunks_exact(4) {
                    if short(program, 0)? == 0 {
                        continue;
                    }
                    let id = short(program, 2)? & 0x1fff;
                    if id == 0 || id == 0x1fff || self.pmt.replace(id).is_some_and(|p| p != id) {
                        return Err("ts");
                    }
                }
            } else {
                if body[0] != 2 {
                    return Err("ts");
                }
                let mut pos = 12 + usize::from(short(body, 10)? & 0xfff);
                while pos < body.len() {
                    let id = short(body, pos + 1)? & 0x1fff;
                    if id == 0 || id == 0x1fff {
                        return Err("ts");
                    }
                    match body[pos] {
                        kind @ (0x1b | 0x24) if self.video.is_none_or(|v| v == (id, kind)) => {
                            self.video = Some((id, kind))
                        }
                        0x0f if self.audio.is_none_or(|a| a == id) => self.audio = Some(id),
                        0x15 => {}
                        _ => return Err("ts"),
                    }
                    pos += 5 + usize::from(short(body, pos + 3)? & 0xfff);
                }
                if pos != body.len() || self.video.is_none() {
                    return Err("ts");
                }
            }
        } else if self.video.is_some_and(|v| v.0 == pid) {
            if !matches!(payload, [0, 0, 1, 0xe0..=0xef, ..]) {
                return Err("ts");
            }
            self.has_video = true;
        } else if self.audio == Some(pid) {
            if !matches!(payload, [0, 0, 1, 0xbd | 0xc0..=0xdf, ..]) {
                return Err("ts");
            }
            self.has_audio = true;
        }
        Ok(())
    }

    pub fn end_segment(&mut self) -> Result<()> {
        if !self.has_video || !self.tail.is_empty() {
            return Err("ts");
        }
        self.has_video = false;
        Ok(())
    }

    pub fn finish(self) -> Result<()> {
        if self.video.is_none() || self.audio.is_some() && !self.has_audio {
            return Err("ts");
        }
        Ok(())
    }
}

fn number(bytes: &[u8], at: usize) -> Result<u32> {
    let raw = bytes.get(at..at + 4).ok_or("mp4")?;
    Ok(u32::from_be_bytes(raw.try_into().unwrap()))
}

type BoxData<'a> = (&'a [u8; 4], &'a [u8]);

fn boxes(mut data: &[u8]) -> Result<Vec<BoxData<'_>>> {
    let mut result = Vec::new();
    while !data.is_empty() {
        if result.len() >= 65536 {
            return Err("mp4");
        }
        let size = number(data, 0)?;
        let kind: &[u8; 4] = data.get(4..8).ok_or("mp4")?.try_into().unwrap();
        let (header, len) = if size == 1 {
            if number(data, 8)? != 0 {
                return Err("mp4");
            }
            (16, number(data, 12)? as usize)
        } else {
            (8, size as usize)
        };
        if matches!(
            kind,
            b"pssh" | b"senc" | b"saiz" | b"saio" | b"sinf" | b"tenc" | b"encv" | b"enca"
        ) {
            return Err("mp4");
        }
        result.push((kind, data.get(header..len).ok_or("mp4")?));
        data = &data[len..];
    }
    Ok(result)
}

fn one<'a>(items: &[BoxData<'a>], key: &[u8; 4]) -> Result<&'a [u8]> {
    let mut matching = items.iter().filter(|(k, _)| *k == key);
    let value = matching.next().ok_or("mp4")?.1;
    if matching.next().is_some() {
        return Err("mp4");
    }
    Ok(value)
}

#[derive(Default)]
pub(super) struct Mp4 {
    video: Option<u32>,
    audio: Option<u32>,
    sequence: Option<u32>,
}

impl Mp4 {
    pub fn init(data: &[u8]) -> Result<Self> {
        let items = boxes(data)?;
        if data.get(4..8) != Some(b"ftyp")
            || one(&items, b"ftyp")?.len() < 8
            || items
                .iter()
                .any(|&(k, _)| !matches!(k, b"ftyp" | b"moov" | b"free" | b"skip" | b"wide"))
        {
            return Err("mp4");
        }
        let moov = boxes(one(&items, b"moov")?)?;
        one(&moov, b"mvhd")?;
        let mut info = Self::default();
        for &(kind, track) in &moov {
            if kind != b"trak" {
                continue;
            }
            let trak = boxes(track)?;
            let header = one(&trak, b"tkhd")?;
            let id = number(
                header,
                match header.first() {
                    Some(0) => 12,
                    Some(1) => 20,
                    _ => return Err("mp4"),
                },
            )?;
            if id == 0 || info.video == Some(id) || info.audio == Some(id) {
                return Err("mp4");
            }
            let mdia = boxes(one(&trak, b"mdia")?)?;
            let handler = one(&mdia, b"hdlr")?.get(8..12).ok_or("mp4")?;
            let minf = boxes(one(&mdia, b"minf")?)?;
            let stbl = boxes(one(&minf, b"stbl")?)?;
            let stsd = one(&stbl, b"stsd")?;
            if number(stsd, 4)? != 1 {
                return Err("mp4");
            }
            let sample = boxes(&stsd[8..])?;
            match (handler, sample.as_slice()) {
                (b"vide", [(b"avc1" | b"avc3" | b"hvc1" | b"hev1", payload)])
                    if info.video.is_none() && payload.len() >= 78 =>
                {
                    boxes(&payload[78..])?;
                    info.video = Some(id);
                }
                (b"soun", [(b"mp4a", payload)]) if info.audio.is_none() && payload.len() >= 28 => {
                    boxes(&payload[28..])?;
                    info.audio = Some(id);
                }
                _ => return Err("mp4"),
            }
        }
        if info.video.is_none()
            || !boxes(one(&moov, b"mvex")?)?
                .iter()
                .any(|&(k, _)| k == b"trex")
        {
            return Err("mp4");
        }
        Ok(info)
    }

    pub fn fragment(&mut self, data: &[u8]) -> Result<()> {
        let mut media = false;
        let mut movie = false;
        for (kind, bytes) in boxes(data)? {
            match kind {
                b"moof" => {
                    let moof = boxes(bytes)?;
                    let header = one(&moof, b"mfhd")?;
                    let sequence = number(header, 4)?;
                    if header[0] != 0
                        || self
                            .sequence
                            .is_some_and(|prev| sequence != prev.wrapping_add(1))
                    {
                        return Err("mp4");
                    }
                    self.sequence = Some(sequence);
                    let mut has_track = false;
                    for (kind, payload) in moof {
                        if kind != b"traf" {
                            continue;
                        }
                        let traf = boxes(payload)?;
                        let id = number(one(&traf, b"tfhd")?, 4)?;
                        if self.video != Some(id) && self.audio != Some(id) {
                            return Err("mp4");
                        }
                        if !traf
                            .iter()
                            .any(|&(k, t)| k == b"trun" && number(t, 4).is_ok_and(|n| n > 0))
                        {
                            return Err("mp4");
                        }
                        has_track = true;
                    }
                    if !has_track {
                        return Err("mp4");
                    }
                    movie = true;
                }
                b"mdat" if !bytes.is_empty() => media = true,
                b"styp" | b"sidx" | b"free" | b"skip" | b"emsg" | b"prft" => {}
                _ => return Err("mp4"),
            }
        }
        if !media || !movie {
            return Err("mp4");
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const INIT: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/init.mp4");
    const FIRST: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/seg0.m4s");
    const SECOND: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/seg1.m4s");
    const TS: &[u8] = include_bytes!("../../../../../windows-tests/Segmented/fixtures/ts/seg0.ts");
    #[test]
    fn windows_fragments_are_accepted_once_in_order() {
        let mut mp4 = Mp4::init(INIT).unwrap();
        mp4.fragment(FIRST).unwrap();
        let mut skipped = SECOND.to_vec();
        let mfhd = SECOND.windows(4).position(|k| k == b"mfhd").unwrap();
        skipped[mfhd + 11] = 3;
        assert!(mp4.fragment(&skipped).is_err());
        mp4.fragment(SECOND).unwrap();
        assert!(mp4.fragment(FIRST).is_err());
        assert!(Mp4::init(INIT)
            .unwrap()
            .fragment(&FIRST[..FIRST.len() - 1])
            .is_err());
        let mut encrypted = INIT.to_vec();
        let codec = INIT.windows(4).position(|k| k == b"avc1").unwrap();
        encrypted[codec..codec + 4].copy_from_slice(b"encv");
        assert!(Mp4::init(&encrypted).is_err());
    }
    #[test]
    fn ts_validation_handles_partial_reads_and_rejects_truncation_or_scrambling() {
        let mut ts = Transport::default();
        for chunk in TS.chunks(37) {
            ts.feed(chunk).unwrap()
        }
        ts.end_segment().unwrap();
        ts.feed(include_bytes!(
            "../../../../../windows-tests/Segmented/fixtures/ts/seg1.ts"
        ))
        .unwrap();
        ts.end_segment().unwrap();
        ts.finish().unwrap();
        let mut bad = Transport::default();
        bad.feed(&TS[..TS.len() - 1]).unwrap();
        assert!(bad.end_segment().is_err());
        let mut scrambled = TS.to_vec();
        scrambled[3] |= 0x40;
        assert!(Transport::default().feed(&scrambled).is_err());
    }
}
