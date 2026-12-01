"""Build only the validated 512 MiB / 1 vCPU envelope from a local dependency."""
import importlib.util,hashlib
from pathlib import Path
R=Path(__file__).resolve().parents[1]
SOURCE=R.parent/'NBT-Dev/src/BMW-NBT-Emulator'

def envelope(image,output,ram,cpus,smp_adapter=False):
    if ram!=512 or cpus!=1 or smp_adapter:
        raise ValueError('This optimization package supports the validated 512 MiB / 1 vCPU profile only')
    file=SOURCE/'outputs/NBT_emulation_research/boot_experiment.py'
    spec=importlib.util.spec_from_file_location('nbt_boot_local',file)
    module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)
    if not hasattr(module,'validate_qtime_frequency_adapter'):
        raise RuntimeError('请先更新 BMW-NBT-Emulator 至包含 4488cdad 时钟修复的版本。')
    result=module.make_envelope(image,output,provide_memory=True,memory_layout='nbt-map',startup_max_cpus=1,qemu_clock_adapter=True)
    result['clock_adapter']={'implementation':'upstream-64bit-TSC-qtime','loader_sha256':hashlib.sha256(file.read_bytes()).hexdigest(),'source_commit':'4488cdadcd07dbc816db9b8a3f8d0baa49ccabce'}
    return result
