"""Copy just DynamicEuropa's machine prefab and add bank-casino indicators."""
from copy import deepcopy
from pathlib import Path
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
source = Path('/mnt/data/SteamLibrary/steamapps/compatdata/602960/pfx/drive_c/users/steamuser/'
              'AppData/Local/Daedalic Entertainment GmbH/Barotrauma/WorkshopMods/Installed/'
              '2532991202/Items/Misc/misc.xml')
document = ET.parse(source)
original = document.find('.//Item[@identifier="slotmachine"]')
assert original is not None
machine = deepcopy(original)
machine.set('description', 'Winnings are paid directly from the submarine bank. '
            'If funds are insufficient, only the available balance is paid. '
            'Nominal return: 97%. Applies to multiplayer campaign submarines only.')

for element in list(machine):
    condition = element.find('Conditional')
    if condition is None:
        condition = element.find('IsActiveConditional')
    if condition is None:
        continue
    original_tag = condition.get('HasTag') or condition.get('HasStatusTag')
    if original_tag not in ('jackpot', 'win', 'lose'):
        continue
    indicator = deepcopy(element)
    condition = indicator.find('Conditional')
    if condition is None:
        condition = indicator.find('IsActiveConditional')
    condition.attrib.clear()
    condition.set('HasTag', {'jackpot': 'casinojackpot', 'win': 'casinowin', 'lose': 'casinoloss'}[original_tag])
    machine.append(indicator)

assert len(machine.findall('./CustomInterface/Button')) == 1
for effect in machine.findall('./CustomInterface/Button/StatusEffect'):
    guard = ET.SubElement(effect, 'Conditional', HasTag='neq casinomanaged')
    if effect.get('target', '').lower() == 'contained':
        guard.set('targetcontainer', 'true')
for effect in machine.findall('.//StatusEffect'):
    if effect.get('SetTags') in ('disabled', 'ready'):
        ET.SubElement(effect, 'Conditional', HasTag='neq casinomanaged')

# Match the original container positions relative to the machine's sprite center.
for index in range(1, 4):
    for symbol in ('seven', 'king', 'queen', 'spade', 'heart', 'diamond', 'club'):
        sprite = document.find(f'.//Item[@identifier="sm_symbol_{symbol}"]/Sprite')
        assert sprite is not None
        reel = ET.SubElement(machine, 'DecorativeSprite', texture=sprite.get('texture'),
                             sourcerect=sprite.get('sourcerect'), origin='0.5,0.5', depth='0.598',
                             offset=f'{38 + (index - 1) * 32 - 70.5},-27.5')
        ET.SubElement(reel, 'Conditional', HasTag=f'casinoreel{index}_{symbol}')

component = ET.SubElement(machine, 'ItemComponent')
for tag, sound, frequency in (
    ('Rolling', 'Content/Sounds/UI/UIswitch2.ogg', '2.0'),
    ('casinojackpot', 'Content/Sounds/ClubMusic_alien.ogg', '1.35'),
):
    effect = ET.SubElement(component, 'StatusEffect', type='Always', target='This')
    ET.SubElement(effect, 'Conditional', HasTag=tag)
    ET.SubElement(effect, 'Sound', file=sound, loop='true', range='250', volume='1',
                  frequencymultiplier=frequency)
    if tag == 'casinojackpot':
        ET.SubElement(effect, 'ParticleEmitter', particle='confetti', scalemin='0.35', scalemax='0.5',
                      anglemin='20', anglemax='160', distancemin='30', distancemax='50',
                      emitinterval='0.25', particleamount='10', velocitymin='120', velocitymax='200')

tray = ET.SubElement(machine, 'ItemContainer', capacity='1', maxstacksize='1',
                     canbeselected='false', hideitems='true', allowaccess='false', allowdraganddrop='false')
ET.SubElement(tray, 'Containable', items='gamblingchip')

items = ET.Element('Items')
ET.SubElement(items, 'Override').append(machine)
ET.indent(items, space='  ')
(root / 'Items').mkdir(exist_ok=True)
ET.ElementTree(items).write(root / 'Items/slotmachine.xml', encoding='utf-8', xml_declaration=True)
print('Generated Items/slotmachine.xml; original mod unchanged.')
