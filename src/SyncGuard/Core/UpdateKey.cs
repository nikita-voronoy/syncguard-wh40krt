namespace SyncGuard.Core
{
    /// <summary>
    /// The public half of the key that update packages are signed with (RSA, 3072 bits).
    /// Made by tools/SyncGuard.Pack keygen. The private half stays with whoever builds the mod;
    /// replacing this key cuts every installed copy off from updates signed with the old one.
    /// </summary>
    internal static class UpdateKey
    {
        public const string Modulus = "u8k3uTkHQK3EY+Dpvy/H8ulVog10Xyc23C2iyk6yv3/xYIEt8atdVTBCODwqy2k3JfyOy/tNWJNhOKMdOpRQtCn8wDvTHfBT2ZGSoPOrXnVPcp9/ABngHrFj9DSnJ908UBRcWwsGpykImV5YvJW4Ukksg2Nk+b9PZGBusabQAsKkE6tlXO5GsipFp9Rapzippet2qWBo3KxyfWpzkjVuC6+y46+IFX5cRtmjiDfFvf2PK6X4dkLabjBtnMqYjTnWSaEnz2AJTd4UOvz2Npvl45ky1og9n/82tDsnSe1uwHJtBe8dBG+q/jlspneFeI3dFqSm+ESiE83lsF+fFjEFUTJ5mfzTl8016Sqogc/wcuGvvFOujbN9KqdHBBNTfpUu8ubo7Qmk+Ad03w91BPbMftxOuh7nWHd5ZmVlkghkp79RwWrPRLbLx2Ne/34w9EYEbdz6g4ft5y4udw17Ji0d2UEWsOi4LvRmjQvnVVlUud9fP93aTQrS+dwI3BjT15cR";

        public const string Exponent = "AQAB";
    }
}
