//! TLS for the port (control-port.md section 4): rustls with ring, TLS 1.3 only. The certificate is made at first
//! start (ECDSA P-256 with `rcgen`, CN `Kiln control port`, valid 10 years; the key file 0600), or the host's own
//! (`KILN_CONTROL_TLS_CERT` and `_KEY`, PEM). The pin is the SHA-256 of the key (SubjectPublicKeyInfo), so a certificate
//! renewed with the same key keeps it; a missing certificate is made again from the kept key.

use super::{TLS_CERT_FILE, TLS_KEY_FILE};
use crate::control::auth_store::write_private;
use crate::control::proto;
use crate::{Error, ErrorCode, Result};
use rustls::pki_types::pem::PemObject;
use rustls::pki_types::{CertificateDer, PrivateKeyDer};
use std::path::{Path, PathBuf};
use std::sync::Arc;

pub const COMMON_NAME: &str = "Kiln control port";
pub const VALID_YEARS: i32 = 10;

pub struct Identity {
    pub config: Arc<rustls::ServerConfig>,
    /// `sha256//<base64>` of the key.
    pub pin: String,
    /// The key (and certificate) were made now.
    pub generated: bool,
}

fn tls_err(what: &str, e: impl std::fmt::Display) -> Error {
    Error::new(ErrorCode::Internal, format!("{what}: {e}"))
}

/// The identity: the host's own files, else `tls-cert.pem`/`tls-key.pem` in `state_dir` (made when missing).
pub fn load_or_create(state_dir: &Path, own: Option<&(PathBuf, PathBuf)>) -> Result<Identity> {
    let (chain, key, generated) = match own {
        Some((cert, key)) => (read_chain(cert)?, read_key(key)?, false),
        None => own_or_generated(state_dir)?,
    };
    let pin = proto::pin_of_cert(chain.first().ok_or_else(|| Error::invalid("the certificate file holds no certificate"))?.as_ref())
        .ok_or_else(|| Error::invalid("the certificate cannot be read (not X.509 DER inside the PEM)"))?;
    Ok(Identity { config: server_config(chain, key)?, pin, generated })
}

/// The pin of a PEM certificate file (its first certificate): what `kilnctl control status` shows.
pub fn pin_of_file(path: &Path) -> Result<String> {
    let chain = read_chain(path)?;
    proto::pin_of_cert(chain[0].as_ref()).ok_or_else(|| Error::invalid(format!("{}: not an X.509 certificate", path.display())))
}

/// TLS 1.3 only, no client certificates, and no 0-RTT: early data can be replayed, and a login or an op must never
/// be (rustls' default, set here so a change of default cannot turn it on).
pub fn server_config(chain: Vec<CertificateDer<'static>>, key: PrivateKeyDer<'static>) -> Result<Arc<rustls::ServerConfig>> {
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let mut cfg = rustls::ServerConfig::builder_with_provider(provider)
        .with_protocol_versions(&[&rustls::version::TLS13])
        .map_err(|e| tls_err("TLS 1.3", e))?
        .with_no_client_auth()
        .with_single_cert(chain, key)
        .map_err(|e| Error::invalid(format!("the TLS certificate and key do not work together: {e}")))?;
    cfg.max_early_data_size = 0;
    cfg.send_half_rtt_data = false;
    Ok(Arc::new(cfg))
}

fn read_chain(path: &Path) -> Result<Vec<CertificateDer<'static>>> {
    let chain = CertificateDer::pem_file_iter(path)
        .map_err(|e| Error::invalid(format!("{}: {e}", path.display())))?
        .collect::<std::result::Result<Vec<_>, _>>()
        .map_err(|e| Error::invalid(format!("{}: {e}", path.display())))?;
    if chain.is_empty() {
        return Err(Error::invalid(format!("{}: no certificate in it", path.display())));
    }
    Ok(chain)
}

fn read_key(path: &Path) -> Result<PrivateKeyDer<'static>> {
    PrivateKeyDer::from_pem_file(path).map_err(|e| Error::invalid(format!("{}: no private key in it ({e})", path.display())))
}

fn own_or_generated(state_dir: &Path) -> Result<(Vec<CertificateDer<'static>>, PrivateKeyDer<'static>, bool)> {
    let key_path = state_dir.join(TLS_KEY_FILE);
    let cert_path = state_dir.join(TLS_CERT_FILE);
    let (key_pair, generated) = match std::fs::read_to_string(&key_path) {
        Ok(pem) => (rcgen::KeyPair::from_pem(&pem).map_err(|e| Error::invalid(format!("{}: {e}", key_path.display())))?, false),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            let kp = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).map_err(|e| tls_err("making the TLS key", e))?;
            write_private(&key_path, kp.serialize_pem().as_bytes())?;
            (kp, true)
        }
        Err(e) => return Err(Error::new(ErrorCode::Io, format!("{}: {e}", key_path.display()))),
    };
    if generated || !cert_path.exists() {
        let cert = self_signed(&key_pair)?;
        crate::util::write_atomic(&cert_path, cert.pem().as_bytes())?;
    }
    let key = PrivateKeyDer::from_pem_slice(key_pair.serialize_pem().as_bytes()).map_err(|e| tls_err("the TLS key", e))?;
    Ok((read_chain(&cert_path)?, key, generated))
}

/// CN `Kiln control port`, valid from today for 10 years. Clients pin the key, never the name.
fn self_signed(key: &rcgen::KeyPair) -> Result<rcgen::Certificate> {
    let mut params = rcgen::CertificateParams::new(Vec::<String>::new()).map_err(|e| tls_err("certificate parameters", e))?;
    let mut dn = rcgen::DistinguishedName::new();
    dn.push(rcgen::DnType::CommonName, COMMON_NAME);
    params.distinguished_name = dn;
    let (y, m, d, ..) = crate::util::utc_secs(crate::util::now_unix());
    let (y, m, d) = (y as i32, m as u8, d as u8);
    params.not_before = rcgen::date_time_ymd(y, m, d);
    // 29 February has no twin ten years on in most years
    params.not_after = rcgen::date_time_ymd(y + VALID_YEARS, m, if m == 2 && d == 29 { 28 } else { d });
    params.self_signed(key).map_err(|e| tls_err("making the TLS certificate", e))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn generated_once_and_pinned_by_key() {
        let d = std::env::temp_dir().join(format!("km-ctl-tls-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        let a = load_or_create(&d, None).unwrap();
        assert!(a.generated && a.pin.starts_with("sha256//") && a.pin.len() == 8 + 44);
        assert_eq!(a.config.max_early_data_size, 0, "no 0-RTT: early data could be replayed");
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(std::fs::metadata(d.join(TLS_KEY_FILE)).unwrap().permissions().mode() & 0o777, 0o600);
        }
        let b = load_or_create(&d, None).unwrap();
        assert!(!b.generated);
        assert_eq!(a.pin, b.pin);
        // the pin is the key's: a certificate made again from the same key keeps it
        let pem = std::fs::read_to_string(d.join(TLS_KEY_FILE)).unwrap();
        let kp = rcgen::KeyPair::from_pem(&pem).unwrap();
        use rcgen::PublicKeyData;
        assert_eq!(proto::pin_of_spki(&kp.subject_public_key_info()), a.pin);
        std::fs::remove_file(d.join(TLS_CERT_FILE)).unwrap();
        let c = load_or_create(&d, None).unwrap();
        assert_eq!(c.pin, a.pin);
        // the host's own files
        let own = (d.join(TLS_CERT_FILE), d.join(TLS_KEY_FILE));
        assert_eq!(load_or_create(&d, Some(&own)).unwrap().pin, a.pin);
        let missing = (d.join("none.pem"), d.join(TLS_KEY_FILE));
        assert!(load_or_create(&d, Some(&missing)).is_err());
        let _ = std::fs::remove_dir_all(&d);
    }
}
