"""Normalize the product roster and mass policy into Unity's array serialization."""
import hashlib,json,shutil
from pathlib import Path
W=Path(__file__).resolve().parent;display=W.parents[1];resource=W/'Assets/Resources'
catalogue=json.loads((display/'robot_catalogue.json').read_text());policy_bytes=(display/'battery_defaults.json').read_bytes();policy=json.loads(policy_bytes)
tuning_bytes=(display/'tuning_defaults.json').read_bytes();tuning=json.loads(tuning_bytes)
rows=[]
for robot in catalogue['robots']:
 rid=robot['id'];mass=policy['robots'][rid]
 rows.append(dict(id=rid,mass=mass,drive_speed_m_s=robot['motor_profile']['maximum_linear_speed_m_s'],turn_speed_deg_s=robot['motor_profile']['maximum_turn_speed_deg_s'],modes=[slot['mode'] for slot in robot['weapon_slots']],weapon_rpm=tuning['weapon_rpm'][rid]))
assert len({row['id'] for row in rows})==len(rows)
shutil.copyfile(display/'battery_defaults.json',resource/'battery_defaults.json')
(resource/'runtime_roster.json').write_text(json.dumps(dict(schema_version=1,battery_defaults_sha256=hashlib.sha256(policy_bytes).hexdigest(),tuning_defaults_sha256=hashlib.sha256(tuning_bytes).hexdigest(),robots=rows),indent=2)+'\n')
print('ROSTER',len(rows),'DEFAULTS_SHA',hashlib.sha256(policy_bytes).hexdigest())
