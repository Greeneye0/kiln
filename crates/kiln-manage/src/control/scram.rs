//! SCRAM with Argon2id, bound to the TLS channel (control-port.md section 3; RFC 5802/7677's message flow, RFC 9266's
//! `tls-exporter`). Both halves: the server's check ([`server_check`], [`server_signature`]) and the client's
//! ([`ClientLogin`]: the KDF floor, the channel binding, the proof, the server's signature). Test vector:
//! schema/fixtures/control/scram.json.
//!
//! | Value | How it is made |
//! |---|---|
//! | `SaltedPassword` | `Argon2id(password (UTF-8, NFC), salt, kdf)`, 32 bytes, version 0x13, no secret or data |
//! | `ClientKey` | `HMAC-SHA256(SaltedPassword, "Client Key")` |
//! | `StoredKey` | `SHA-256(ClientKey)` |
//! | `ServerKey` | `HMAC-SHA256(SaltedPassword, "Server Key")` |
//!
//! `AuthMessage = "kiln-control/1 scram\n" + user + "\n" + cnonce + "\n" + snonce + "\n" + hex(salt) + "\n" +
//! kdf canonical JSON + "\n" + hex(cb)`; `proof = ClientKey XOR HMAC(StoredKey, AuthMessage)`;
//! `serverSignature = HMAC(ServerKey, AuthMessage)`.

use super::proto::{self, CBIND, CB_LEN, Kdf, LoginChallenge, LoginFinish, LoginOk, LoginStart, SCRAM_LABEL, Verifier, ct_eq, hex, unhex};
use crate::{Error, ErrorCode, Result};
use hmac::{Hmac, KeyInit, Mac};
use sha2::{Digest, Sha256};

pub type Key = [u8; 32];

fn hmac(key: &[u8], data: &[u8]) -> Key {
    let mut m = <Hmac<Sha256> as KeyInit>::new_from_slice(key).expect("HMAC takes any key length");
    m.update(data);
    let mut out = [0u8; 32];
    out.copy_from_slice(&m.finalize().into_bytes());
    out
}

/// Random bytes from the OS.
pub fn random<const N: usize>() -> Result<[u8; N]> {
    let mut b = [0u8; N];
    getrandom::fill(&mut b).map_err(|e| Error::new(ErrorCode::Internal, format!("the OS gave no random bytes: {e}")))?;
    Ok(b)
}

/// `Argon2id(password (UTF-8, NFC), salt, kdf)`, 32 bytes. Checks the KDF's floor and ceiling first.
pub fn salted_password(password: &str, salt: &[u8], kdf: &Kdf) -> Result<Key> {
    use unicode_normalization::UnicodeNormalization;
    kdf.check().map_err(|why| Error::new(ErrorCode::Refused, why))?;
    let params = argon2::Params::new(kdf.m, kdf.t, kdf.p, Some(32)).map_err(|e| Error::invalid(format!("argon2 parameters: {e}")))?;
    let a = argon2::Argon2::new(argon2::Algorithm::Argon2id, argon2::Version::V0x13, params);
    let nfc: String = password.nfc().collect();
    let mut out = [0u8; 32];
    a.hash_password_into(nfc.as_bytes(), salt, &mut out).map_err(|e| Error::invalid(format!("argon2: {e}")))?;
    Ok(out)
}

pub fn client_key(salted: &Key) -> Key {
    hmac(salted, b"Client Key")
}

pub fn stored_key(client_key: &Key) -> Key {
    let mut out = [0u8; 32];
    out.copy_from_slice(&Sha256::digest(client_key));
    out
}

pub fn server_key(salted: &Key) -> Key {
    hmac(salted, b"Server Key")
}

/// The verifier the server keeps for a password: never the password itself.
pub fn make_verifier(password: &str, salt: &[u8], kdf: &Kdf) -> Result<Verifier> {
    let salted = salted_password(password, salt, kdf)?;
    Ok(Verifier { salt: hex(salt), kdf: kdf.clone(), stored_key: hex(&stored_key(&client_key(&salted))), server_key: hex(&server_key(&salted)) })
}

/// [`make_verifier`] with a fresh 16-byte salt and the default KDF: what a client sends to set a password.
pub fn new_verifier(password: &str) -> Result<Verifier> {
    make_verifier(password, &random::<16>()?, &Kdf::default())
}

/// Does `password` match `v`? (The daemon checks `KILN_CONTROL_PASSWORD` against the stored verifier at start, so an
/// unchanged password keeps its salt and the launcher's stored one stays right.)
pub fn verifier_matches(password: &str, v: &Verifier) -> Result<bool> {
    let salt = unhex(&v.salt).ok_or_else(|| Error::invalid("the salt is not hex"))?;
    let salted = salted_password(password, &salt, &v.kdf)?;
    let want = unhex(&v.stored_key).ok_or_else(|| Error::invalid("storedKey is not hex"))?;
    Ok(ct_eq(&stored_key(&client_key(&salted)), &want))
}

/// The `AuthMessage`.
pub fn auth_message(user: &str, cnonce: &str, snonce: &str, salt: &[u8], kdf: &Kdf, cb: &[u8]) -> String {
    format!("{SCRAM_LABEL}\n{user}\n{cnonce}\n{snonce}\n{}\n{}\n{}", hex(salt), kdf.canonical_json(), hex(cb))
}

/// `ClientKey XOR HMAC(StoredKey, AuthMessage)`.
pub fn client_proof(client_key: &Key, auth_message: &str) -> Key {
    let sig = hmac(&stored_key(client_key), auth_message.as_bytes());
    let mut p = [0u8; 32];
    for i in 0..32 {
        p[i] = client_key[i] ^ sig[i];
    }
    p
}

/// The server's check: `SHA-256(proof XOR HMAC(StoredKey, AuthMessage)) == StoredKey`, in constant time. A proof of
/// another length fails after the same work.
pub fn server_check(stored_key: &Key, proof: &[u8], auth_message: &str) -> bool {
    let sig = hmac(stored_key, auth_message.as_bytes());
    let mut ck = [0u8; 32];
    for i in 0..32 {
        ck[i] = proof.get(i).copied().unwrap_or(0) ^ sig[i];
    }
    let ok = ct_eq(&Sha256::digest(ck), stored_key);
    ok & (proof.len() == 32)
}

/// `HMAC(ServerKey, AuthMessage)`.
pub fn server_signature(server_key: &Key, auth_message: &str) -> Key {
    hmac(server_key, auth_message.as_bytes())
}

/// A key from hex, exactly 32 bytes.
pub fn key_from_hex(s: &str) -> Option<Key> {
    unhex(s)?.try_into().ok()
}

/// The client's checks of a challenge, before any Argon2id (section 3, "The client's floor"): the server must do the
/// channel binding, and its `kdf` and salt must meet the floor (and stay under the ceiling).
pub fn check_challenge(ch: &LoginChallenge) -> Result<Vec<u8>> {
    if ch.cbind.as_deref() != Some(CBIND) {
        return Err(Error::new(ErrorCode::Refused, "the server does not bind the login to the TLS connection (no tls-exporter); refusing to sign in")
            .with_detail(serde_json::json!({"reason": "no_channel_binding"})));
    }
    ch.kdf.check().map_err(|why| Error::new(ErrorCode::Refused, format!("refusing to sign in: {why}")).with_detail(serde_json::json!({"reason": "kdf_floor"})))?;
    let salt = unhex(&ch.salt).ok_or_else(|| Error::new(ErrorCode::Refused, "the server's salt is not hex"))?;
    if salt.len() < proto::SALT_MIN || salt.len() > proto::SALT_MAX {
        return Err(Error::new(ErrorCode::Refused, format!("refusing to sign in: the server's salt has {} bytes (at least 16)", salt.len()))
            .with_detail(serde_json::json!({"reason": "kdf_floor"})));
    }
    if ch.snonce.len() != 64 || unhex(&ch.snonce).is_none() || ch.sid.is_empty() || ch.sid.len() > 128 {
        return Err(Error::new(ErrorCode::Refused, "the server's login answer is malformed"));
    }
    Ok(salt)
}

/// The client's half of a login. `start` → `POST /v1/login/start`; [`ClientLogin::finish`] with the challenge and the
/// connection's exporter (`cb`) → `POST /v1/login/finish` on that same connection; [`ClientProof::verify`] with the
/// answer before the session is used.
pub struct ClientLogin {
    user: String,
    password: String,
    cnonce: String,
}

/// What [`ClientLogin::finish`] keeps to check the server's signature.
pub struct ClientProof {
    server_key: Key,
    auth_message: String,
    /// The salt and KDF the server used (the launcher stores them with the pin after a good login).
    pub salt: String,
    pub kdf: Kdf,
}

impl ClientLogin {
    pub fn new(user: &str, password: &str) -> Result<(ClientLogin, LoginStart)> {
        let cnonce = hex(&random::<32>()?);
        let start = LoginStart { user: user.to_string(), cnonce: cnonce.clone(), cbind: CBIND.into() };
        Ok((ClientLogin { user: user.to_string(), password: password.to_string(), cnonce }, start))
    }

    /// Checks the challenge ([`check_challenge`]), runs Argon2id and makes the proof for this connection's `cb`.
    pub fn finish(self, ch: &LoginChallenge, cb: &[u8]) -> Result<(LoginFinish, ClientProof)> {
        let salt = check_challenge(ch)?;
        if cb.len() != CB_LEN {
            return Err(Error::new(ErrorCode::Refused, "no TLS channel binding on this connection (TLS 1.3 needed)"));
        }
        let salted = salted_password(&self.password, &salt, &ch.kdf)?;
        let ck = client_key(&salted);
        let am = auth_message(&self.user, &self.cnonce, &ch.snonce, &salt, &ch.kdf, cb);
        let proof = client_proof(&ck, &am);
        Ok((
            LoginFinish { sid: ch.sid.clone(), proof: hex(&proof) },
            ClientProof { server_key: server_key(&salted), auth_message: am, salt: hex(&salt), kdf: ch.kdf.clone() },
        ))
    }
}

impl ClientProof {
    /// The server must know the verifier: its signature over this login's `AuthMessage` (constant time).
    pub fn verify(&self, ok: &LoginOk) -> Result<()> {
        let want = server_signature(&self.server_key, &self.auth_message);
        match unhex(&ok.server_signature) {
            Some(got) if ct_eq(&got, &want) => Ok(()),
            _ => Err(Error::new(ErrorCode::AuthFailed, "the server's signature is wrong: it does not know this login's password")),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const VECTOR: &str = include_str!("../../../../schema/fixtures/control/scram.json");

    fn s<'a>(v: &'a serde_json::Value, k: &str) -> &'a str {
        v[k].as_str().unwrap_or_else(|| panic!("{k}"))
    }

    /// The fixture was made by an independent implementation (Python: `cryptography`'s Argon2id, `hmac`, `hashlib`).
    #[test]
    fn test_vector() {
        let v: serde_json::Value = serde_json::from_str(VECTOR).unwrap();
        let input = &v["input"];
        let out = &v["expected"];
        let kdf: Kdf = serde_json::from_value(input["kdf"].clone()).unwrap();
        let salt = unhex(s(input, "salt")).unwrap();
        let cb = unhex(s(input, "cb")).unwrap();
        let salted = salted_password(s(input, "password"), &salt, &kdf).unwrap();
        assert_eq!(hex(&salted), s(out, "saltedPassword"));
        // the password is NFC-normalized: the decomposed form gives the same key
        let salted_nfd = salted_password(s(input, "passwordNfd"), &salt, &kdf).unwrap();
        assert_eq!(salted_nfd, salted);
        let ck = client_key(&salted);
        assert_eq!(hex(&ck), s(out, "clientKey"));
        assert_eq!(hex(&stored_key(&ck)), s(out, "storedKey"));
        assert_eq!(hex(&server_key(&salted)), s(out, "serverKey"));
        let am = auth_message(s(input, "user"), s(input, "cnonce"), s(input, "snonce"), &salt, &kdf, &cb);
        assert_eq!(am, s(out, "authMessage"));
        let proof = client_proof(&ck, &am);
        assert_eq!(hex(&proof), s(out, "proof"));
        assert_eq!(hex(&server_signature(&server_key(&salted), &am)), s(out, "serverSignature"));
        let stored = stored_key(&ck);
        assert!(server_check(&stored, &proof, &am));
        // another cb (a relay's connection) fails
        let other = auth_message(s(input, "user"), s(input, "cnonce"), s(input, "snonce"), &salt, &kdf, &[0u8; 32]);
        assert!(!server_check(&stored, &proof, &other));
        // a short or flipped proof fails
        assert!(!server_check(&stored, &proof[..31], &am));
        let mut flipped = proof;
        flipped[0] ^= 1;
        assert!(!server_check(&stored, &flipped, &am));
        // the verifier form
        let ver = make_verifier(s(input, "password"), &salt, &kdf).unwrap();
        assert_eq!(ver.stored_key, s(out, "storedKey"));
        assert!(ver.check().is_ok());
        assert!(verifier_matches(s(input, "password"), &ver).unwrap());
        assert!(!verifier_matches("not the password", &ver).unwrap());
    }

    fn challenge(kdf: Kdf, salt_len: usize, cbind: Option<&str>) -> LoginChallenge {
        LoginChallenge { sid: "s1".into(), snonce: "ab".repeat(32), salt: "11".repeat(salt_len), kdf, cbind: cbind.map(String::from) }
    }

    #[test]
    fn client_refuses_weak_kdf_and_no_channel_binding() {
        let floor = |r: Result<Vec<u8>>| {
            let e = r.unwrap_err();
            assert_eq!(e.code, ErrorCode::Refused);
            e.detail.unwrap()["reason"].as_str().unwrap().to_string()
        };
        assert!(check_challenge(&challenge(Kdf::default(), 16, Some(CBIND))).is_ok());
        assert_eq!(floor(check_challenge(&challenge(Kdf { m: 1024, ..Kdf::default() }, 16, Some(CBIND)))), "kdf_floor");
        assert_eq!(floor(check_challenge(&challenge(Kdf { t: 1, ..Kdf::default() }, 16, Some(CBIND)))), "kdf_floor");
        assert_eq!(floor(check_challenge(&challenge(Kdf { alg: "pbkdf2".into(), ..Kdf::default() }, 16, Some(CBIND)))), "kdf_floor");
        assert_eq!(floor(check_challenge(&challenge(Kdf::default(), 8, Some(CBIND)))), "kdf_floor");
        assert_eq!(floor(check_challenge(&challenge(Kdf::default(), 16, None))), "no_channel_binding");
        assert_eq!(floor(check_challenge(&challenge(Kdf::default(), 16, Some("tls-unique")))), "no_channel_binding");
        // ClientLogin::finish refuses before any Argon2id, and without a 32-byte cb
        let (login, start) = ClientLogin::new("owner", "a long password").unwrap();
        assert_eq!(start.cbind, CBIND);
        assert_eq!(start.cnonce.len(), 64);
        assert!(login.finish(&challenge(Kdf { m: 4096, ..Kdf::default() }, 16, Some(CBIND)), &[0; 32]).is_err());
        let (login, _) = ClientLogin::new("owner", "a long password").unwrap();
        assert!(login.finish(&challenge(Kdf::default(), 16, Some(CBIND)), &[]).is_err());
    }

    #[test]
    fn client_and_server_agree() {
        let ver = new_verifier("correct horse battery").unwrap();
        let (login, start) = ClientLogin::new("owner", "correct horse battery").unwrap();
        let ch = LoginChallenge { sid: "x".into(), snonce: hex(&[7u8; 32]), salt: ver.salt.clone(), kdf: ver.kdf.clone(), cbind: Some(CBIND.into()) };
        let cb = [9u8; 32];
        let (fin, pending) = login.finish(&ch, &cb).unwrap();
        let salt = unhex(&ver.salt).unwrap();
        let am = auth_message(&start.user, &start.cnonce, &ch.snonce, &salt, &ver.kdf, &cb);
        let stored = key_from_hex(&ver.stored_key).unwrap();
        assert!(server_check(&stored, &unhex(&fin.proof).unwrap(), &am));
        let sig = server_signature(&key_from_hex(&ver.server_key).unwrap(), &am);
        let ok = LoginOk { session: "kcs_x".into(), server_signature: hex(&sig), role: proto::Role::Owner, user: "owner".into(), expires_at: String::new() };
        assert!(pending.verify(&ok).is_ok());
        let bad = LoginOk { server_signature: hex(&[0u8; 32]), ..ok };
        assert_eq!(pending.verify(&bad).unwrap_err().code, ErrorCode::AuthFailed);
    }
}
