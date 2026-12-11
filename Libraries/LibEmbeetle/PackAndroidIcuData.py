import json
import lzma
from pathlib import Path
import re
import subprocess
import sys
import tempfile


def make_data_source(data_symbol, data_size, packed_path, packed_size):
    assembly = (
        '.pushsection .rodata.embeetle_packed_icu_data,"a",%progbits',
        '.balign 16',
        '.globl embeetle_packed_icu_data',
        '.hidden embeetle_packed_icu_data',
        '.type embeetle_packed_icu_data,%object',
        'embeetle_packed_icu_data:',
        f'.incbin {json.dumps(packed_path.as_posix(), ensure_ascii=False)}',
        '.size embeetle_packed_icu_data, .-embeetle_packed_icu_data',
        '.popsection',
        '.pushsection .bss.embeetle_icu_data,"aw",%nobits',
        '.balign 16',
        f'.globl {data_symbol}',
        f'.hidden {data_symbol}',
        f'.type {data_symbol},%object',
        '.globl embeetle_icu_data',
        '.hidden embeetle_icu_data',
        f'{data_symbol}:',
        'embeetle_icu_data:',
        f'.zero {data_size}',
        f'.size {data_symbol}, .-{data_symbol}',
        '.popsection',
    )
    literal = '\n'.join(f'    {json.dumps(line + chr(10), ensure_ascii=False)}' for line in assembly)
    return (
        '#include <cstddef>\n\n'
        f'extern "C" std::size_t const embeetle_packed_icu_size = {packed_size};\n'
        f'extern "C" std::size_t const embeetle_icu_data_size = {data_size};\n\n'
        f'asm(\n{literal}\n);\n'
    )


def main():
    ar, nm, objcopy, archive, source, packed_path = sys.argv[1:]
    source = Path(source)
    packed_path = Path(packed_path)
    members = subprocess.check_output([ar, 't', archive], text=True).splitlines()
    if len(members) != 1:
        raise ValueError('Expected one object in the ICU static data archive')

    with tempfile.TemporaryDirectory(dir=source.parent) as scratch:
        data_object = Path(scratch) / 'icu.o'
        data_object.write_bytes(subprocess.check_output([ar, 'p', archive, members[0]]))
        symbols = subprocess.check_output([nm, '--defined-only', '--format=posix', data_object], text=True)
        match = re.search(r'^(icudt\w*_dat) R ([0-9a-f]+) ([0-9a-f]+)$', symbols, re.MULTILINE | re.IGNORECASE)
        if match is None:
            raise ValueError('Could not locate the read-only ICU data symbol')
        data_symbol, offset, size = match.groups()
        offset, size = int(offset, 16), int(size, 16)
        section = Path(scratch) / 'rodata.bin'
        subprocess.run([objcopy, '--dump-section', f'.rodata={section}', data_object], check=True)
        data = section.read_bytes()[offset:offset + size]

    if len(data) != size or data[2:4] != b'\xda\x27' or data[12:16] != b'CmnD':
        raise ValueError('Invalid ICU common data package')
    packed = lzma.compress(data, preset=6)
    packed_path.write_bytes(packed)
    source.write_text(make_data_source(data_symbol, len(data), packed_path, len(packed)), encoding='utf-8')


if __name__ == '__main__':
    main()
