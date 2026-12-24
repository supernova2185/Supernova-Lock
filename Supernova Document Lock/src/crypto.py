"""
AES-256-GCM 加密核心
"""

import os
import struct
from cryptography.hazmat.primitives.kdf.pbkdf2 import PBKDF2HMAC
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

MAGIC = b'SNV1'
SALT_SIZE = 32
NONCE_SIZE = 12
KDF_ITERATIONS = 480_000


def _derive_key(password, salt):
    kdf = PBKDF2HMAC(
        algorithm=hashes.SHA256(),
        length=32,
        salt=salt,
        iterations=KDF_ITERATIONS,
    )
    return kdf.derive(password.encode('utf-8'))


def encrypt_file(filepath, password):
    """加密文件，返回 .snlock 文件路径"""
    with open(filepath, 'rb') as f:
        data = f.read()

    salt = os.urandom(SALT_SIZE)
    nonce = os.urandom(NONCE_SIZE)
    key = _derive_key(password, salt)
    aesgcm = AESGCM(key)
    ciphertext = aesgcm.encrypt(nonce, data, None)

    file_name = os.path.basename(filepath).encode('utf-8')
    locked_path = filepath + '.snlock'

    with open(locked_path, 'wb') as f:
        f.write(MAGIC)                              # 4B
        f.write(salt)                                # 32B
        f.write(nonce)                               # 12B
        f.write(struct.pack('<I', len(file_name)))   # 4B
        f.write(file_name)                           # NB
        f.write(ciphertext)                          # rest

    return locked_path


def decrypt_file(locked_path, password, output_dir=None):
    """解密文件，返回临时文件路径"""
    with open(locked_path, 'rb') as f:
        magic = f.read(4)
        if magic != MAGIC:
            raise ValueError("不是 Supernova 加密文件")
        salt = f.read(SALT_SIZE)
        nonce = f.read(NONCE_SIZE)
        name_len = struct.unpack('<I', f.read(4))[0]
        file_name = f.read(name_len).decode('utf-8')
        ciphertext = f.read()

    key = _derive_key(password, salt)
    aesgcm = AESGCM(key)

    try:
        data = aesgcm.decrypt(nonce, ciphertext, None)
    except Exception:
        raise ValueError("密码错误")

    if output_dir is None:
        output_dir = os.path.join(
            os.environ.get('LOCALAPPDATA', os.path.expanduser('~')),
            'Supernova', 'temp'
        )
    os.makedirs(output_dir, exist_ok=True)

    output_path = os.path.join(output_dir, file_name)
    with open(output_path, 'wb') as f:
        f.write(data)

    return output_path


def is_locked_file(filepath):
    """判断是否为 Supernova 加密文件"""
    try:
        with open(filepath, 'rb') as f:
            return f.read(4) == MAGIC
    except Exception:
        return False


def get_original_name(locked_path):
    """获取加密前的原始文件名"""
    try:
        with open(locked_path, 'rb') as f:
            if f.read(4) != MAGIC:
                return os.path.basename(locked_path)
            f.read(SALT_SIZE + NONCE_SIZE)
            name_len = struct.unpack('<I', f.read(4))[0]
            return f.read(name_len).decode('utf-8')
    except Exception:
        return os.path.basename(locked_path)
