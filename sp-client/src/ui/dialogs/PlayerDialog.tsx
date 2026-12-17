import { useStore } from '@tanstack/react-store';
import { DraggableDialog } from './DraggableDialog';
import { RpgHorizontalSeparator } from '../components/RpgHorizontalSeparator';
import { RpgVerticalSeparator } from '../components/RpgVerticalSeparator';
import { RpgSlider } from '../components/RpgSlider';
import { RpgCheckbox } from '../components/RpgCheckbox';
import { playerDialogStore, setMovementSpeed, setAttackSpeed, setAttackRange, setDamage, setTransparency, setAttackType, setCastSpeed, setAttackMode, setRunMode, setAllowDashAttack, setGhostEffect, setChilledEffect, setBerserkedEffect, setGender, setSkinColor, setUnderwearColorIndex, setHairStyleIndex } from '../store/PlayerDialog.store';
import { AttackType, Gender, SkinColor } from '../../Types';

interface PlayerDialogProps {
    position: { x: number; y: number };
    onClose: () => void;
    zIndex?: number;
    onBringToFront?: () => void;
}

export function PlayerDialog({
    position,
    onClose,
    zIndex,
    onBringToFront,
}: PlayerDialogProps) {
    const gender = useStore(playerDialogStore, (state) => state.gender);
    const skinColor = useStore(playerDialogStore, (state) => state.skinColor);
    const underwearColorIndex = useStore(playerDialogStore, (state) => state.underwearColorIndex);
    const hairStyleIndex = useStore(playerDialogStore, (state) => state.hairStyleIndex);
    const movementSpeed = useStore(playerDialogStore, (state) => state.movementSpeed);
    const attackSpeed = useStore(playerDialogStore, (state) => state.attackSpeed);
    const attackRange = useStore(playerDialogStore, (state) => state.attackRange);
    const damage = useStore(playerDialogStore, (state) => state.damage);
    const transparency = useStore(playerDialogStore, (state) => state.transparency);
    const attackType = useStore(playerDialogStore, (state) => state.attackType);
    const castSpeed = useStore(playerDialogStore, (state) => state.castSpeed);
    const attackMode = useStore(playerDialogStore, (state) => state.attackMode);
    const runMode = useStore(playerDialogStore, (state) => state.runMode);
    const allowDashAttack = useStore(playerDialogStore, (state) => state.allowDashAttack);
    const ghostEffect = useStore(playerDialogStore, (state) => state.ghostEffect);
    const chilledEffect = useStore(playerDialogStore, (state) => state.chilledEffect);
    const berserkedEffect = useStore(playerDialogStore, (state) => state.berserkedEffect);

    return (
        <DraggableDialog
            title="캐릭터"
            position={position}
            id="player-dialog"
            zIndex={zIndex}
            onBringToFront={onBringToFront}
            onContextMenu={(e) => {
                e.preventDefault();
                onClose();
            }}
        >
            <div style={{ display: 'flex', flexDirection: 'row', flex: 1, minHeight: 0, minWidth: '380px' }}>
                <div style={{ flex: 1, minWidth: 0, overflow: 'auto', paddingRight: 8 }}>
                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        이동 속도
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[movementSpeed]}
                            onValueChange={(value) => setMovementSpeed(value[0])}
                            min={0}
                            max={100}
                            step={1}
                        />
                    </div>

                    <RpgHorizontalSeparator />

                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        시전 속도
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[castSpeed]}
                            onValueChange={(value) => setCastSpeed(value[0])}
                            min={1}
                            max={100}
                            step={1}
                        />
                    </div>

                    <RpgHorizontalSeparator />

                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        공격 속도
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[attackSpeed]}
                            onValueChange={(value) => setAttackSpeed(value[0])}
                            min={1}
                            max={100}
                            step={1}
                        />
                    </div>

                    <RpgHorizontalSeparator />

                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        공격 거리
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[attackRange]}
                            onValueChange={(value) => setAttackRange(value[0])}
                            min={1}
                            max={20}
                            step={1}
                        />
                    </div>

                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        공격력
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[damage]}
                            onValueChange={(value) => setDamage(value[0])}
                            min={1}
                            max={1000}
                            step={1}
                        />
                    </div>

                    <RpgHorizontalSeparator />

                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        공격 방식
                    </div>
                    <div className="rpg-zoom-container">
                        <select
                            id="attack-type-select"
                            className="rpg-select"
                            value={attackType}
                            onChange={(e) => setAttackType(Number(e.target.value) as AttackType)}
                        >
                            <option value={AttackType.NoInterrupt}>경직 없음</option>
                            <option value={AttackType.Interrupt}>경직</option>
                            <option value={AttackType.InterruptKnockback}>경직 + 밀치기</option>
                        </select>
                    </div>

                    <RpgHorizontalSeparator />

                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="attack-mode-checkbox"
                            label="전투 모드"
                            checked={attackMode}
                            onCheckedChange={(checked) => setAttackMode(checked === true)}
                        />
                    </div>

                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="run-mode-checkbox"
                            label="달리기 모드"
                            checked={runMode}
                            onCheckedChange={(checked) => setRunMode(checked === true)}
                        />
                    </div>

                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="allow-dash-attack-checkbox"
                            label="돌진 공격 허용"
                            checked={allowDashAttack}
                            onCheckedChange={(checked) => setAllowDashAttack(checked === true)}
                        />
                    </div>
                </div>
                <RpgVerticalSeparator />
                <div style={{ flex: 1, minWidth: 0, overflow: 'auto', paddingLeft: 8 }}>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>성별</div>
                        <select
                            id="gender-select"
                            className="rpg-select"
                            value={gender}
                            onChange={(e) => setGender(e.target.value as Gender)}
                            style={{ width: '100%' }}
                        >
                            <option value={Gender.MALE}>남성</option>
                            <option value={Gender.FEMALE}>여성</option>
                        </select>
                    </div>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>피부색</div>
                        <select
                            id="skin-color-select"
                            className="rpg-select"
                            value={skinColor}
                            onChange={(e) => setSkinColor(e.target.value as SkinColor)}
                            style={{ width: '100%' }}
                        >
                            <option value={SkinColor.Light}>밝은 살색</option>
                            <option value={SkinColor.Tanned}>구릿빛</option>
                            <option value={SkinColor.Dark}>어두운 살색</option>
                        </select>
                    </div>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>머리 스타일</div>
                        <select
                            id="hair-style-select"
                            className="rpg-select"
                            value={hairStyleIndex}
                            onChange={(e) => setHairStyleIndex(Number(e.target.value))}
                            style={{ width: '100%' }}
                        >
                            <option value={0}>스타일 1</option>
                            <option value={1}>스타일 2</option>
                            <option value={2}>스타일 3</option>
                            <option value={3}>스타일 4</option>
                            <option value={4}>스타일 5</option>
                            <option value={5}>스타일 6</option>
                            <option value={6}>스타일 7</option>
                            <option value={7}>스타일 8</option>
                        </select>
                    </div>
                    <div style={{ marginBottom: '3px' }}>
                        <div className="rpg-section-title" style={{ marginBottom: '3px' }}>속옷 색상</div>
                        <select
                            id="underwear-color-select"
                            className="rpg-select"
                            value={underwearColorIndex}
                            onChange={(e) => setUnderwearColorIndex(Number(e.target.value))}
                            style={{ width: '100%' }}
                        >
                            {[0, 1, 2, 3, 4, 5, 6, 7].map((i) => (
                                <option key={i} value={i}>
                                    색상 {i + 1}
                                </option>
                            ))}
                        </select>
                    </div>
                    <RpgHorizontalSeparator />
                    <div className="rpg-section-title" style={{ marginTop: '6px', marginBottom: '0px' }}>
                        투명도
                    </div>
                    <div className="rpg-zoom-container">
                        <RpgSlider
                            value={[transparency]}
                            onValueChange={(value) => setTransparency(value[0])}
                            min={0}
                            max={100}
                            step={1}
                        />
                    </div>
                    <RpgHorizontalSeparator />
                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="ghost-effect-checkbox"
                            label="잔상 효과"
                            checked={ghostEffect}
                            onCheckedChange={(checked) => setGhostEffect(checked === true)}
                        />
                    </div>
                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="chilled-effect-checkbox"
                            label="냉기 효과"
                            checked={chilledEffect}
                            onCheckedChange={(checked) => setChilledEffect(checked === true)}
                        />
                    </div>
                    <div className="rpg-zoom-container" style={{ marginTop: '6px', marginBottom: '6px' }}>
                        <RpgCheckbox
                            id="berserked-effect-checkbox"
                            label="광폭화 효과"
                            checked={berserkedEffect}
                            onCheckedChange={(checked) => setBerserkedEffect(checked === true)}
                        />
                    </div>
                </div>
            </div>
        </DraggableDialog>
    );
}
