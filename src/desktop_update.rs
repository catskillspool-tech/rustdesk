use hbb_common::{
    anyhow::anyhow,
    bail,
    base64::{engine::general_purpose::STANDARD, Engine as _},
    ResultType,
};
use serde_derive::{Deserialize, Serialize};

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub(crate) use windows::{command, start_optional_checks};
#[cfg(windows)]
pub(crate) fn current_product_version() -> ResultType<String> {
    Ok(windows::pe_product_version(&std::env::current_exe()?)?.text())
}

const FEED: &str = "https://bungalowportal.com/desktop/updates/desktop-remote/latest.json";
const DOWNLOAD_BASE: &str = "https://bungalowportal.com/desktop/updates/desktop-remote";
const MAX_ENVELOPE: u64 = 64 * 1024;
const MAX_INSTALLER: u64 = 2 * 1024 * 1024 * 1024;

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd)]
struct Version([u16; 4]);

impl Version {
    fn parse(text: &str) -> ResultType<Self> {
        let parts: Vec<_> = text.split('.').collect();
        if !matches!(parts.len(), 3 | 4) {
            bail!("Version requires three or four decimal parts");
        }
        let mut numbers = [0; 4];
        for (index, part) in parts.iter().enumerate() {
            if part.is_empty()
                || part.len() > 5
                || !part.bytes().all(|c| c.is_ascii_digit())
                || (part.len() > 1 && part.starts_with('0'))
            {
                bail!("Version is not canonical");
            }
            numbers[index] = part.parse()?;
        }
        Ok(Self(numbers))
    }

    fn text(self) -> String {
        format!("{}.{}.{}.{}", self.0[0], self.0[1], self.0[2], self.0[3])
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Envelope {
    payload: String,
    signature: String,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Release {
    product: String,
    format: u32,
    version: String,
    download_url: String,
    bytes: u64,
    sha256: String,
    published: String,
}

fn canonical_base64(text: &str) -> ResultType<Vec<u8>> {
    let bytes = STANDARD.decode(text)?;
    if STANDARD.encode(&bytes) != text {
        bail!("Base64 must use its canonical padded form");
    }
    Ok(bytes)
}

fn verify_envelope(
    raw: &[u8],
    installed: Version,
    public_key: &[u8],
) -> ResultType<Option<Release>> {
    if raw.len() as u64 > MAX_ENVELOPE {
        bail!("Update envelope is too large");
    }
    let envelope: Envelope = serde_json::from_slice(raw)?;
    let payload = canonical_base64(&envelope.payload)?;
    let signature = canonical_base64(&envelope.signature)?;
    if payload.len() > 32 * 1024 {
        bail!("Update payload is too large");
    }
    ring::signature::UnparsedPublicKey::new(
        &ring::signature::RSA_PKCS1_2048_8192_SHA256,
        public_key,
    )
    .verify(&payload, &signature)
    .map_err(|_| anyhow!("Update signature verification failed"))?;
    // Interpret only the exact bytes authenticated above, never reserialized JSON.
    let release: Release = serde_json::from_slice(&payload)?;
    if release.product != "DesktopRemote" || release.format != 1 {
        bail!("Unsupported update product or format");
    }
    let version = Version::parse(&release.version)?;
    let expected_url = format!(
        "{DOWNLOAD_BASE}/DesktopRemote-Setup-{}.exe",
        release.version
    );
    if release.download_url != expected_url {
        bail!("Update URL is outside the exact release channel");
    }
    if release.bytes == 0 || release.bytes > MAX_INSTALLER {
        bail!("Invalid installer size");
    }
    if release.sha256.len() != 64 || !release.sha256.bytes().all(|c| c.is_ascii_hexdigit()) {
        bail!("Invalid installer SHA-256");
    }
    let published = chrono::DateTime::parse_from_rfc3339(&release.published)?;
    if published.offset().local_minus_utc() != 0 || !release.published.ends_with('Z') {
        bail!("Publication time must use UTC Z");
    }
    if version < installed {
        bail!("Refusing an update downgrade");
    }
    Ok((version > installed).then_some(release))
}

#[cfg(test)]
mod tests {
    use super::*;
    const KEY: &[u8] = include_bytes!("desktop_update/fixtures/test-public.der");
    const VALID: &[u8] = include_bytes!("desktop_update/fixtures/valid.json");

    #[test]
    fn authenticated_release_requires_an_increasing_numeric_version() {
        let current = Version::parse("1.5.5").unwrap();
        assert_eq!(current, Version::parse("1.5.5.0").unwrap());
        let release = verify_envelope(VALID, current, KEY).unwrap().unwrap();
        assert_eq!(release.version, "1.5.5.1");
        assert!(
            verify_envelope(VALID, Version::parse("1.5.5.1").unwrap(), KEY)
                .unwrap()
                .is_none()
        );
        assert!(verify_envelope(VALID, Version::parse("1.6.0").unwrap(), KEY).is_err());
        assert!(Version::parse("01.5.5").is_err());
        assert!(Version::parse("1.5.65536").is_err());
    }

    #[test]
    fn altered_signatures_duplicate_and_unknown_envelope_fields_are_rejected() {
        let current = Version::parse("1.5.5").unwrap();
        let mut envelope: serde_json::Value = serde_json::from_slice(VALID).unwrap();
        envelope["signature"] = "AAAA".into();
        assert!(verify_envelope(&serde_json::to_vec(&envelope).unwrap(), current, KEY).is_err());
        envelope = serde_json::from_slice(VALID).unwrap();
        envelope["extra"] = "unexpected".into();
        assert!(verify_envelope(&serde_json::to_vec(&envelope).unwrap(), current, KEY).is_err());
        assert!(verify_envelope(
            br#"{"payload":"AA==","payload":"AA==","signature":"AA=="}"#,
            current,
            KEY
        )
        .is_err());
    }

    #[test]
    fn authenticated_invalid_product_url_and_duplicate_payload_are_rejected() {
        for raw in [
            include_bytes!("desktop_update/fixtures/wrong-product.json").as_slice(),
            include_bytes!("desktop_update/fixtures/wrong-url.json").as_slice(),
            include_bytes!("desktop_update/fixtures/duplicate-payload.json").as_slice(),
        ] {
            assert!(verify_envelope(raw, Version::parse("1.5.5").unwrap(), KEY).is_err());
        }
    }
}
