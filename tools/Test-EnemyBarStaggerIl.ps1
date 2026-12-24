[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PluginDll,
    [Parameter(Mandatory = $true)][string]$CecilPath,
    [Parameter(Mandatory = $true)][string]$InteropDir
)
# Compiled-IL guard for the 1.2.38 focused-enemy COLUMN and the corpse-own clone proof.
# Text/comment checks cannot prove that the shipped binary really paints ONE centred column (distance, name, bar,
# health, compact stagger), really places that column against the projected head, really freezes a REAL kill, really
# classifies a limb through the anatomical enum, and really refuses a dead existing copy. This asserts the emitted IL:
#   * EnemyBar.Draw calls DrawStaggerRow exactly once after DrawLabel, reads the frozen state through BarPolicy.FreezeBook,
#     and records the drawn frame (RecordDrawn) only AFTER the paint - so the frozen kill frame runs on its own 0.30 s +
#     0.15 s clock and a frame that never reached the screen cannot authorise a freeze;
#   * Name and health share the header. The status row under the bar reserves both colours together.
#   * DrawStaggerRow uses the same measured width as DrawLabel and owns
#     its style/content/font size, scales through StaggerFontPixels/StaggerMinFontPixels, wraps through StaggerRows,
#     clamps through StaggerAvailableWidth/StaggerRowY, and colours the text from BarPolicy.StaggerText* - it never
#     touches NameContent/PartContent/NumbersContent, the weakspot colour, the C-Foam amber or the bar anchor mode;
#   * EnemyBar.Tick refreshes through ReadStagger + BarPolicy.StaggerLine exactly once;
#   * OnDeath/OnSetup/OnDespawn are read-only, match the dead object on native pointer AND instance id (never on the
#     species/DataID), and FreezeDeath captures the rect the player last saw while dropping the weakspot/stagger claims;
#   * every drawn-frame / frozen-frame decision is the pure BarPolicy.FreezeBook: EnemyBar.Draw records the drawn object
#     only AFTER the paint, FreezeDeath refuses through TryBeginFreeze before it writes anything, a Setup of ANOTHER object
#     may not clear the current target or its frozen frame, a Despawn of the frozen owner keeps the frozen text for the
#     full 0.30 s + 0.15 s, and every unusable frame drops the drawn record through UnusableFrame;
#   * EnemyFocus computes the printed PlayerDistance with Vector3.Distance (local player -> enemy), not the ray hit;
#   * ReadStagger reads the game's destroyable-limb facts (m_destruction + HasDestruction + IsDestroyed + m_healthMax,
#     and NOT the current m_health), classifies the limb through CD_CharacterDestructionCollider.m_bodyPart and
#     BarPolicy.BodyGroup (never eLimbDamageType/m_type), aggregates the two groups through StaggerGroupBuilder,
#     excludes the head limb, gates both part items on GameData.HealthData.HitreactOnLimbDestruction through
#     BarPolicy.LimbBreakIsHitreact, and reads the normal item as DamageUntilHitreact ALONE - it must not read the
#     Dam_EnemyDamageBase.m_damBuildToHitreact accumulator (that stays with the 1.2.24 green digits);
#   * the installed Modules-ASM interop really defines CharacterDestruction.CD_BodypartType with the pinned values,
#     CD_CharacterDestructionCollider.m_bodyPart of that type, and Dam_EnemyDamageLimb.m_health/m_healthMax/
#     m_destruction of the expected types; eLimbDamageType is pinned as the unrelated Normal/Weakspot/Armor enum;
#   * CorpseFeedback.FadeRenderer asks CorpseFade.IsSafeInput (so a dangerous candidate cannot be armed), and
#     FadeRendererCast.Observe really scans the GameObject AND its children for registrations;
#   * CorpseFade.TryNative reads Decay.m_decayRenderer and refuses through FadeRendererCast.HasLiveCopy before Play.
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $PluginDll -PathType Leaf)) { throw "Plugin assembly is missing: $PluginDll" }
if (-not (Test-Path -LiteralPath $CecilPath -PathType Leaf)) { throw "Mono.Cecil is required to inspect compiled IL: $CecilPath" }
if (-not (Test-Path -LiteralPath $InteropDir -PathType Container)) { throw "GTFO interop directory is missing: $InteropDir" }
$modulesPath = Join-Path $InteropDir 'Modules-ASM.dll'
if (-not (Test-Path -LiteralPath $modulesPath -PathType Leaf)) { throw "GTFO Modules interop is missing: $modulesPath" }
Add-Type -Path (Resolve-Path -LiteralPath $CecilPath).Path

function Show($instructions) {
    $all = @($instructions | ForEach-Object { $_.ToString() })
    $visible = @($all | Select-Object -First 20)
    $text = $visible -join ' | '
    if ($all.Count -gt $visible.Count) { $text += " | ... ($($all.Count) instructions)" }
    return $text
}
function Find-CallIndices($instructions, [string]$declaringType, [string]$name) {
    $found = @()
    for ($i = 0; $i -lt $instructions.Count; $i++) {
        $operand = $instructions[$i].Operand
        if ($operand -is [Mono.Cecil.MethodReference] -and $operand.Name -eq $name -and
            $null -ne $operand.DeclaringType -and $operand.DeclaringType.FullName -eq $declaringType) { $found += $i }
    }
    return $found
}
function Find-FieldIndices($instructions, [string]$declaringType, [string]$name) {
    $found = @()
    for ($i = 0; $i -lt $instructions.Count; $i++) {
        $operand = $instructions[$i].Operand
        if ($operand -is [Mono.Cecil.FieldReference] -and $operand.Name -eq $name -and
            $null -ne $operand.DeclaringType -and $operand.DeclaringType.FullName -eq $declaringType) { $found += $i }
    }
    return $found
}
function Find-TypeMentions($instructions, [string]$typeName) {
    $found = @()
    for ($i = 0; $i -lt $instructions.Count; $i++) {
        $operand = $instructions[$i].Operand
        if ($null -eq $operand) { continue }
        $text = $operand.ToString()
        if ($text -like "*$typeName*") { $found += $i }
    }
    return $found
}

$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $PluginDll).Path)
$interop = $null
try {
    $module = $assembly.MainModule
    $bar = $module.GetType('HawChow.GTFOKillFeed.EnemyBar')
    if ($null -eq $bar) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.EnemyBar.' }
    $barPolicy = $module.GetType('HawChow.GTFOKillFeed.BarPolicy')
    if ($null -eq $barPolicy) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.BarPolicy.' }

    # ---- Draw order ----------------------------------------------------------------------------------------------
    $draw = @($bar.Methods | Where-Object { $_.Name -eq 'Draw' -and $_.HasBody })
    if ($draw.Count -ne 1) { throw 'EnemyBar.Draw must exist exactly once with a body.' }
    $drawIl = @($draw[0].Body.Instructions)
    $drawRow = Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.EnemyBar' 'DrawStaggerRow'
    $drawLabel = Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.EnemyBar' 'DrawLabel'
    if ($drawRow.Count -ne 1 -or $drawLabel.Count -ne 1 -or $drawRow[0] -lt $drawLabel[0]) {
        throw "EnemyBar.Draw must call DrawStaggerRow exactly once and after DrawLabel. IL: $(Show $drawIl)"
    }

    # ---- The row is left-anchored to the name's real first glyph ------------------------------------------------
    foreach ($requiredMethod in @('StaggerFontPixels', 'StaggerMinFontPixels', 'StaggerTokens', 'StaggerRows',
        'StaggerAvailableWidth', 'StaggerRowLeft', 'StaggerRowY', 'CenterRowX', 'StackRows', 'PlaceBlock',
        'HeadPointBox', 'ColumnWidth', 'RectsOverlap',
        'DistanceText', 'DeathAlpha', 'StaggerJoin', 'NoteFontPixels', 'RowGap', 'TextOriginX',
        'LimbBreakIsHitreact', 'ThresholdValue', 'IsUsableThreshold', 'StaggerTokenCount')) {
        if (@($barPolicy.Methods | Where-Object { $_.Name -eq $requiredMethod -and $_.HasBody }).Count -ne 1) {
            throw "BarPolicy.$requiredMethod must exist exactly once with a body."
        }
    }
    foreach ($removed in @('StaggerRowX', 'StaggerRowFits')) {
        if (@($barPolicy.Methods | Where-Object { $_.Name -eq $removed }).Count -ne 0) {
            throw "BarPolicy.$removed (the old centred/refuse-to-draw helper) must not exist any more."
        }
    }
    # 1.2.25: the remaining/current machinery must be GONE. A row that shows the theoretical maximum cannot subtract the
    # live accumulator and cannot print a current durability, so those helpers (and the dash they returned) may not exist.
    foreach ($gone in @('StaggerRemaining', 'RequiredDamage', 'DamageAmount', 'DamageSpan')) {
        if (@($barPolicy.Methods | Where-Object { $_.Name -eq $gone }).Count -ne 0) {
            throw "BarPolicy.$gone (the removed remaining/current formatter) must not exist any more: the row shows the theoretical maximum only."
        }
    }
    if ($null -ne ($barPolicy.Fields | Where-Object { $_.Name -eq 'NoStaggerValue' })) {
        throw 'BarPolicy.NoStaggerValue (the dash an omitted item used to print) must not exist any more.'
    }
    # One value in, so a caller physically cannot hand in a current durability next to the capacity.
    $builderType = $barPolicy.NestedTypes | Where-Object { $_.Name -eq 'StaggerGroupBuilder' }
    if ($null -eq $builderType) { throw 'BarPolicy must keep the nested StaggerGroupBuilder.' }
    $addMethods = @($builderType.Methods | Where-Object { $_.Name -eq 'Add' -and $_.HasBody })
    if ($addMethods.Count -ne 1 -or $addMethods[0].Parameters.Count -ne 1) {
        throw "BarPolicy.StaggerGroupBuilder.Add must take exactly ONE argument (the capacity); found $(if ($addMethods.Count -eq 1) { $addMethods[0].Parameters.Count } else { 'no method' })."
    }
    $rowsMethod = @($barPolicy.Methods | Where-Object { $_.Name -eq 'StaggerRows' -and $_.HasBody })
    if ($rowsMethod.Count -ne 1 -or $rowsMethod[0].Parameters.Count -ne 5) {
        throw "BarPolicy.StaggerRows must be the count-aware five-argument plan (available, fullWidth, firstLineWidth, widestTokenWidth, tokens); found $($rowsMethod[0].Parameters.Count) parameters."
    }
    if ($null -ne ($bar.Fields | Where-Object { $_.Name -eq '_nameOriginX' })) {
        throw 'The status label must not attach to the end of the name.'
    }
    # 1.2.38: the stagger row is centred on the column axis, so the old "name hidden => bar left edge" flag has no reader
    # left. A dead field is worse than no field: it invites the left-anchored behaviour back.
    if ($null -ne ($bar.Fields | Where-Object { $_.Name -eq '_nameOriginValid' })) {
        throw 'EnemyBar._nameOriginValid must stay gone: nothing reads it any more (the row is centred, not left-anchored).'
    }
    if ($null -eq ($bar.Fields | Where-Object { $_.Name -eq 'StaggerLines' -and $_.FieldType.FullName -eq 'System.String[]' })) {
        throw 'EnemyBar must keep the string[] StaggerLines line buffer (the row wraps without allocating and without empty lines).'
    }
    # 1.2.25: ONE maximum per group. The value type keeps only HasValue + Max, and the builder only keeps a maximum, so a
    # minimum cannot come back and a group of 40 + 60 can only ever print 60 (no "40-60" range).
    $groupValues = $barPolicy.NestedTypes | Where-Object { $_.Name -eq 'StaggerGroupValues' }
    if ($null -eq $groupValues) { throw 'BarPolicy must keep the nested StaggerGroupValues.' }
    if ($null -eq ($groupValues.Fields | Where-Object { $_.Name -eq 'Max' -and $_.FieldType.FullName -eq 'System.Single' -and -not $_.IsStatic })) {
        throw 'BarPolicy.StaggerGroupValues must keep the single float Max field.'
    }
    foreach ($goneField in @('MaxMin', 'MaxMax', 'CurrentMin', 'CurrentMax', 'CapacityMin', 'CapacityMax')) {
        if ($null -ne ($groupValues.Fields | Where-Object { $_.Name -eq $goneField })) {
            throw "BarPolicy.StaggerGroupValues.$goneField (a range/current half) must not exist: a group prints one maximum only."
        }
    }
    foreach ($goneField in @('_min', '_currentMin', '_currentMax', '_capacityMin', '_capacityMax')) {
        if ($null -ne ($builderType.Fields | Where-Object { $_.Name -eq $goneField })) {
            throw "BarPolicy.StaggerGroupBuilder.$goneField must not exist: the builder keeps only the maximum."
        }
    }
    # 1.2.25: the green row may only ever describe the CURRENT target, and only while that target is alive.
    if ($null -eq ($bar.Fields | Where-Object { $_.Name -eq '_staggerTargetId' -and $_.FieldType.FullName -eq 'System.Int32' })) {
        throw 'EnemyBar must keep the int _staggerTargetId field that records which enemy the cached row describes.'
    }
    if ($null -eq ($bar.Fields | Where-Object { $_.Name -eq '_haveTarget' -and $_.FieldType.FullName -eq 'System.Boolean' })) {
        throw 'EnemyBar must keep the bool _haveTarget field the row is gated on.'
    }

    $label = @($bar.Methods | Where-Object { $_.Name -eq 'DrawLabel' -and $_.HasBody })
    if ($label.Count -ne 1) { throw 'EnemyBar.DrawLabel must exist exactly once with a body.' }
    $labelIl = @($label[0].Body.Instructions)
    foreach ($field in @('NameY','HealthY','StaggerY','BarY','DistanceY')) {
        if ((Find-FieldIndices $labelIl 'HawChow.GTFOKillFeed.BarPolicy/BarRows' $field).Count -lt 1) { throw "Missing measured bar position $field" }
    }
    if ((Find-CallIndices $labelIl 'UnityEngine.Rect' 'get_xMax').Count -ne 0 -or
        (Find-CallIndices $labelIl 'HawChow.GTFOKillFeed.BarPolicy' 'CenterHeader').Count -ne 1 -or
        (Find-FieldIndices $labelIl 'HawChow.GTFOKillFeed.EnemyBar' '_healthWidth').Count -lt 2 -or
        (Find-CallIndices $labelIl 'HawChow.GTFOKillFeed.EnemyBar' 'DrawLabelText').Count -ne 4) {
        throw 'DrawLabel must centre name and health as a group, without anchoring health to the bar edge.'
    }
    $header = @($barPolicy.Methods | Where-Object { $_.Name -eq 'CenterHeader' -and $_.HasBody })
    if ($header.Count -ne 1 -or
        (Find-CallIndices @($header[0].Body.Instructions) 'HawChow.GTFOKillFeed.BarPolicy' 'JoinedWidth').Count -ne 1 -or
        (Find-CallIndices @($header[0].Body.Instructions) 'HawChow.GTFOKillFeed.BarPolicy' 'CenterRowX').Count -ne 1) {
        throw 'CenterHeader must centre the combined width using the same margin clamp as the distance row.'
    }

    $row = @($bar.Methods | Where-Object { $_.Name -eq 'DrawStaggerRow' -and $_.HasBody })
    if ($row.Count -ne 1) { throw 'EnemyBar.DrawStaggerRow must exist exactly once with a body.' }
    if ($row[0].Parameters.Count -ne 6) {
        throw "EnemyBar.DrawStaggerRow must take (bar, rows, screenWidth, screenHeight, opacity, shadowColor) so it hangs off the reserved slot; found $($row[0].Parameters.Count) parameters."
    }
    if ($row[0].Parameters[1].ParameterType.FullName -ne 'HawChow.GTFOKillFeed.BarPolicy/BarRows') {
        throw "EnemyBar.DrawStaggerRow parameter #1 must be BarPolicy.BarRows; found $($row[0].Parameters[1].ParameterType.FullName)."
    }
    $rowIl = @($row[0].Body.Instructions)
    foreach ($required in @(
        @{ Type = 'BarPolicy'; Name = 'CenterRowX'; Min = 1 },
        @{ Type = 'BarPolicy'; Name = 'StaggerInk'; Min = 1 },
        @{ Type = 'EnemyBar'; Name = 'DrawLabelText'; Min = 1 }
    )) {
        $count = (Find-CallIndices $rowIl "HawChow.GTFOKillFeed.$($required.Type)" $required.Name).Count
        if ($count -lt $required.Min) {
            throw "EnemyBar.DrawStaggerRow must call $($required.Type).$($required.Name) at least $($required.Min) time(s); found $count. IL: $(Show $rowIl)"
        }
    }
    # The row owns its font size: it must write GUIStyle.fontSize itself instead of inheriting DrawLabel's pass.
    if ((Find-CallIndices $rowIl 'UnityEngine.GUIStyle' 'set_fontSize').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must set its own font size (GUIStyle.set_fontSize); it cannot rely on DrawLabel. IL: $(Show $rowIl)"
    }
    # The first glyph is rect + padding + content offset, so the row must read the style padding and offset when it
    # converts the name origin back into a rect x. A plain MiddleCenter -> MiddleLeft swap would not read either.
    if ((Find-CallIndices $rowIl 'UnityEngine.GUIStyle' 'get_padding').Count -lt 1 -or
        (Find-CallIndices $rowIl 'UnityEngine.GUIStyle' 'get_contentOffset').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must place the rect from the style padding + content offset (real first-glyph origin). IL: $(Show $rowIl)"
    }
    if ((Find-CallIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' 'DrawLabel').Count -ne 0) {
        throw 'EnemyBar.DrawStaggerRow must not call DrawLabel: the row owns its layout.'
    }
    # 1.2.38: the row is CENTRED on the column axis through BarPolicy.CenterRowX, and it is painted from the shared plan -
    # so it must not read the name origin, and it reads the plan buffers instead of re-measuring anything.
    foreach ($field in @('_partStacked','_statusWidth','_partHeight')) {
        if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' $field).Count -lt 1 -or
            (Find-FieldIndices $labelIl 'HawChow.GTFOKillFeed.EnemyBar' $field).Count -lt 1) {
            throw "Both status paints must consume the shared layout field $field"
        }
    }
    if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' '_staggerLayout').Count -lt 1 -or
        (Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' 'StaggerLines').Count -lt 1 -or
        (Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' '_staggerWidths').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must paint the planned lines, widths and font (_staggerLayout/_staggerWidths/StaggerLines). IL: $(Show $rowIl)"
    }
    if ((Find-CallIndices $rowIl 'UnityEngine.Rect' 'get_center').Count -lt 1 -or
        (Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.BarPolicy/BarRows' 'StaggerY').Count -lt 1 -or
        (Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.BarPolicy/BarRows' 'BarY').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must centre on Rect.center and hang off the slot the block RESERVED (rows.StaggerY - rows.BarY). IL: $(Show $rowIl)"
    }
    # 1.2.38: the row is PAINTED from the plan that also gave StackRows its height. Recomputing the wrap here would make
    # the drawn row taller than the reserved slot again, so the painter must not plan anything itself.
    foreach ($plannerCall in @('StaggerRows', 'StaggerTokens', 'StaggerAvailableWidth', 'StaggerFontPixels', 'StaggerMinFontPixels', 'StaggerRowY')) {
        if ((Find-CallIndices $rowIl 'HawChow.GTFOKillFeed.BarPolicy' $plannerCall).Count -ne 0) {
            throw "EnemyBar.DrawStaggerRow must not call BarPolicy.${plannerCall}: the layout comes from BuildStaggerLayout. IL: $(Show $rowIl)"
        }
    }
    $planner = @($bar.Methods | Where-Object { $_.Name -eq 'BuildStaggerLayout' -and $_.HasBody })
    if ($planner.Count -ne 1) { throw 'EnemyBar.BuildStaggerLayout must exist exactly once with a body.' }
    $plannerIl = @($planner[0].Body.Instructions)
    foreach ($plannedCall in @('StaggerRows', 'StaggerAvailableWidth', 'StaggerMinFontPixels')) {
        if ((Find-CallIndices $plannerIl 'HawChow.GTFOKillFeed.BarPolicy' $plannedCall).Count -lt 1) {
            throw "EnemyBar.BuildStaggerLayout must plan through BarPolicy.$plannedCall. IL: $(Show $plannerIl)"
        }
    }
    if ((Find-CallIndices $plannerIl 'HawChow.GTFOKillFeed.EnemyBar' 'ClampToWidth').Count -lt 1) {
        throw "EnemyBar.BuildStaggerLayout must clamp an over-long line with an ellipsis. IL: $(Show $plannerIl)"
    }
    $measureColumn2 = @($bar.Methods | Where-Object { $_.Name -eq 'MeasureColumn' -and $_.HasBody })
    if ($measureColumn2.Count -ne 1 -or
        (Find-CallIndices @($measureColumn2[0].Body.Instructions) 'HawChow.GTFOKillFeed.EnemyBar' 'BuildStaggerLayout').Count -lt 1) {
        throw 'EnemyBar.MeasureColumn must build the stagger plan (one pre-layout shared by the block height and the painting).'
    }
    # Head and Screen are the same row: it must never branch on the bar anchor mode.
    if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.Plugin' 'EnemyBarAnchor').Count -ne 0) {
        throw 'EnemyBar.DrawStaggerRow must not read EnemyBar/Anchor: the row works identically in Head and Screen mode.'
    }
    # const float fields are inlined by the compiler, so the colour is asserted on the emitted literals: the three
    # #78DCA0 components must be present, and none of the C-Foam amber components may be.
    function Get-ConstSingle([string]$typeName, [string]$fieldName) {
        $type = $module.GetType($typeName)
        if ($null -eq $type) { throw "Compiled plugin is missing $typeName." }
        $field = $type.Fields | Where-Object { $_.Name -eq $fieldName -and $_.HasConstant }
        if ($null -eq $field) { throw "Missing compile-time constant $typeName.$fieldName." }
        return [single]$field.Constant
    }
    function Count-R4($instructions, [single]$value) {
        $count = 0
        for ($i = 0; $i -lt $instructions.Count; $i++) {
            if ($instructions[$i].OpCode.Name -ne 'ldc.r4') { continue }
            $operand = [single]$instructions[$i].Operand
            if ([Math]::Abs($operand - $value) -lt 0.000001) { $count++ }
        }
        return $count
    }
    # 1.2.24: the row and the damage digits take the fixed green from ONE accessor (BarPolicy.StaggerInk), so a second,
    # slightly different green cannot appear. The accessor itself still emits the pinned #78DCA0 triple - asserted by
    # scripts/Test-StaggerInkIl.ps1 on this same assembly.
    $inkCalls = 0
    for ($i = 0; $i -lt $rowIl.Count; $i++) {
        $inkOperand = $rowIl[$i].Operand
        if ($inkOperand -is [Mono.Cecil.MethodReference] -and $inkOperand.Name -eq 'StaggerInk' -and
            $null -ne $inkOperand.DeclaringType -and $inkOperand.DeclaringType.FullName -eq 'HawChow.GTFOKillFeed.BarPolicy') {
            $inkCalls++
        }
    }
    if ($inkCalls -ne 1) {
        throw "EnemyBar.DrawStaggerRow must take its colour from BarPolicy.StaggerInk exactly once. IL: $(Show $rowIl)"
    }
    foreach ($amber in @('CfoamTagRed', 'CfoamTagGreen', 'CfoamTagBlue')) {
        $value = Get-ConstSingle 'HawChow.GTFOKillFeed.BarPolicy' $amber
        if ((Count-R4 $rowIl $value) -ne 0) {
            throw "EnemyBar.DrawStaggerRow must never borrow the C-Foam amber component BarPolicy.$amber ($value). IL: $(Show $rowIl)"
        }
    }
    foreach ($foreign in @('NameContent', 'PartContent', 'NumbersContent')) {
        if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' $foreign).Count -ne 0) {
            throw "EnemyBar.DrawStaggerRow must not touch ${foreign}: the row has its own GUIContent."
        }
    }
    foreach ($foreignColor in @('_weakspotColor', '_nameColor', '_healthTextColor', '_fillColor')) {
        if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' $foreignColor).Count -ne 0) {
            throw "EnemyBar.DrawStaggerRow must not read ${foreignColor}: the green is a fixed constant."
        }
    }
    if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' '_staggerLayout').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must paint the shared plan (_staggerLayout) instead of the raw tokens. IL: $(Show $rowIl)"
    }
    # 1.2.25: the row is painted only for a LIVE target, so a lost target's row disappears with the target instead of
    # lingering through the bar's fade-out with the previous enemy's numbers.
    if ((Find-FieldIndices $rowIl 'HawChow.GTFOKillFeed.EnemyBar' '_haveTarget').Count -lt 1) {
        throw "EnemyBar.DrawStaggerRow must read _haveTarget and draw nothing once the target is gone. IL: $(Show $rowIl)"
    }
    # The row style itself must be MiddleLeft, not MiddleCenter. TextAnchor.MiddleLeft is ldc.i4.3.
    # 1.2.50: styles are built one per BuildNextStyle call (warmed by PrepareNextStyle, completed by EnsureStyles).
    $styles = @($bar.Methods | Where-Object { $_.Name -eq 'BuildNextStyle' -and $_.HasBody })
    if ($styles.Count -ne 1) { throw 'EnemyBar.BuildNextStyle must exist exactly once with a body.' }
    $warmup = @($bar.Methods | Where-Object { $_.Name -eq 'PrepareNextStyle' -and $_.HasBody })
    if ($warmup.Count -ne 1) { throw 'EnemyBar.PrepareNextStyle must exist exactly once with a body.' }
    $fallback = @($bar.Methods | Where-Object { $_.Name -eq 'EnsureStyles' -and $_.HasBody })
    if ($fallback.Count -ne 1) { throw 'EnemyBar.EnsureStyles must exist exactly once with a body.' }
    $stylesIl = @($styles[0].Body.Instructions)
    $staggerRefs = Find-FieldIndices $stylesIl 'HawChow.GTFOKillFeed.EnemyBar' '_staggerStyle'
    $staggerStore = @($staggerRefs | Where-Object { $stylesIl[$_].OpCode.Name -eq 'stsfld' })
    if ($staggerStore.Count -ne 1) { throw "EnemyBar.BuildNextStyle must assign _staggerStyle exactly once. IL: $(Show $stylesIl)" }
    $styleWindow = @($stylesIl[[Math]::Max(0, $staggerStore[0] - 20)..$staggerStore[0]])
    $leftAlignment = $false
    for ($i = 0; $i + 1 -lt $styleWindow.Count; $i++) {
        if ($styleWindow[$i].OpCode.Name -eq 'ldc.i4.3' -and
            $styleWindow[$i + 1].Operand -is [Mono.Cecil.MethodReference] -and
            $styleWindow[$i + 1].Operand.Name -eq 'set_alignment') { $leftAlignment = $true }
    }
    if (-not $leftAlignment) {
        throw "EnemyBar.BuildNextStyle must give _staggerStyle TextAnchor.MiddleLeft (ldc.i4.3 + set_alignment). IL: $(Show $styleWindow)"
    }
    for ($i = 0; $i -lt $stylesIl.Count; $i++) {
        if ($stylesIl[$i].OpCode.Name -eq 'ldc.i4.4') {
            throw "EnemyBar.BuildNextStyle must not use TextAnchor.MiddleCenter (ldc.i4.4) anywhere. IL: $(Show $stylesIl)"
        }
    }

    # ---- Refresh: one ReadStagger + one StaggerLine per refresh pass, inside the 0.35 s block that already exists.
    $tick = @($bar.Methods | Where-Object { $_.Name -eq 'Tick' -and $_.HasBody })
    if ($tick.Count -ne 1) { throw 'EnemyBar.Tick must exist exactly once with a body.' }
    $tickIl = @($tick[0].Body.Instructions)
    if ((Find-CallIndices $tickIl 'HawChow.GTFOKillFeed.EnemyBar' 'ReadStagger').Count -ne 1) {
        throw "EnemyBar.Tick must refresh the stagger values through ReadStagger exactly once. IL: $(Show $tickIl)"
    }
    if ((Find-CallIndices $tickIl 'HawChow.GTFOKillFeed.BarPolicy' 'StaggerLine').Count -ne 1) {
        throw "EnemyBar.Tick must format the row through BarPolicy.StaggerLine exactly once. IL: $(Show $tickIl)"
    }
    # The token strings are cached on this 0.35 s tick, so the per-frame layout pass never rebuilds them.
    if ((Find-CallIndices $tickIl 'HawChow.GTFOKillFeed.BarPolicy' 'StaggerTokens').Count -lt 1) {
        throw "EnemyBar.Tick must cache the stagger tokens on its refresh tick (no per-frame assembly). IL: $(Show $tickIl)"
    }
    $tokenCountStores = 0
    foreach ($tickInstruction in $tickIl) {
        if ($tickInstruction.OpCode.Name -ne 'stsfld') { continue }
        if ($tickInstruction.Operand -is [Mono.Cecil.FieldReference] -and
            $tickInstruction.Operand.Name -eq '_staggerTokenCount') { $tokenCountStores++ }
    }
    if ($tokenCountStores -lt 1) {
        throw "EnemyBar.Tick must record how many tokens the cached row has. IL: $(Show $tickIl)"
    }

    # 1.2.25: the cached row belongs to ONE enemy. Tick records which enemy it just read and drops the row's text on a
    # switch, so the previous target's numbers can never survive into the new target or into a fade-out.
    function Count-FieldStore($instructions, [string]$declaringType, [string]$name) {
        $count = 0
        for ($i = 0; $i -lt $instructions.Count; $i++) {
            $opCode = $instructions[$i].OpCode.Name
            if ($opCode -ne 'stsfld' -and $opCode -ne 'stfld') { continue }
            $operand = $instructions[$i].Operand
            if ($operand -is [Mono.Cecil.FieldReference] -and $operand.Name -eq $name -and
                $null -ne $operand.DeclaringType -and $operand.DeclaringType.FullName -eq $declaringType) { $count++ }
        }
        return $count
    }
    if ((Count-FieldStore $tickIl 'HawChow.GTFOKillFeed.EnemyBar' '_staggerTargetId') -lt 1) {
        throw "EnemyBar.Tick must record the enemy the row describes in _staggerTargetId. IL: $(Show $tickIl)"
    }
    if ((Count-FieldStore $tickIl 'HawChow.GTFOKillFeed.EnemyBar' '_labelStagger') -lt 2) {
        throw "EnemyBar.Tick must clear _labelStagger on a target switch and then store the new row (2 stores). IL: $(Show $tickIl)"
    }

    # ---- 1.2.38: the centred column, the frozen kill frame and the printed distance --------------------------------
    # Draw must run the frozen kill frame on its OWN clock: the 0.30 s hold + 0.15 s fade cannot be expressed by the
    # ordinary loss fade (which is over at 0.35 s), so the flag has to be read before any alpha is computed.
    if ((Find-FieldIndices $drawIl 'HawChow.GTFOKillFeed.EnemyBar' '_freezes').Count -lt 1 -or
        (Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'get_Frozen').Count -lt 1) {
        throw "EnemyBar.Draw must read the frozen state through BarPolicy.FreezeBook (_freezes.Frozen). IL: $(Show $drawIl)"
    }
    foreach ($drawnOnce in @('DrawLabel', 'DrawStaggerRow')) {
        if ((Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.EnemyBar' $drawnOnce).Count -ne 1) {
            throw "EnemyBar.Draw must call $drawnOnce exactly once per frame. IL: $(Show $drawIl)"
        }
    }
    # The kill intake is read-only and identity-based, so it can never reach into gameplay or match on the species id.
    foreach ($methodName in @('OnDeath', 'OnSetup', 'OnDespawn')) {
        $intake = @($bar.Methods | Where-Object { $_.Name -eq $methodName -and $_.HasBody })
        if ($intake.Count -ne 1 -or $intake[0].Parameters.Count -ne 1 -or -not $intake[0].IsStatic) {
            throw "EnemyBar.$methodName must exist exactly once as a static method taking one EnemyAgent."
        }
    }
    $death = @($bar.Methods | Where-Object { $_.Name -eq 'OnDeath' -and $_.HasBody })
    $deathIl = @($death[0].Body.Instructions)
    if ((Find-CallIndices $deathIl 'HawChow.GTFOKillFeed.EnemyBar' 'SafePointer').Count -lt 1 -or
        (Find-CallIndices $deathIl 'HawChow.GTFOKillFeed.EnemyBar' 'SafeId').Count -lt 1 -or
        (Find-CallIndices $deathIl 'HawChow.GTFOKillFeed.EnemyBar' 'IsFocusedObject').Count -lt 1) {
        throw "EnemyBar.OnDeath must identify the dead object (SafePointer + SafeId) and match it through IsFocusedObject. IL: $(Show $deathIl)"
    }
    if ((Find-CallIndices $deathIl 'Enemies.EnemyAgent' 'get_EnemyDataID').Count -ne 0) {
        throw 'EnemyBar.OnDeath must never match a kill on the species/DataID: every pooled clone of a type shares it.'
    }
    foreach ($forbiddenCall in @('SendSetHealth', 'AddHealth', 'InstantDead', 'SendDestroyLimb', 'SendExplosionForce')) {
        foreach ($instruction in $deathIl) {
            if ($null -ne $instruction.Operand -and $instruction.Operand.ToString().Contains($forbiddenCall)) {
                throw "EnemyBar.OnDeath must stay read-only; found an unsafe call: $forbiddenCall"
            }
        }
    }
    $safePointer = @($bar.Methods | Where-Object { $_.Name -eq 'SafePointer' -and $_.HasBody })
    # `Pointer` is declared on the Il2Cpp interop base type, not on EnemyAgent, so the getter is matched by name only.
    $pointerReads = 0
    if ($safePointer.Count -eq 1) {
        foreach ($instruction in @($safePointer[0].Body.Instructions)) {
            if ($instruction.Operand -is [Mono.Cecil.MethodReference] -and $instruction.Operand.Name -eq 'get_Pointer') {
                $pointerReads++
            }
        }
    }
    if ($safePointer.Count -ne 1 -or $pointerReads -lt 1) {
        throw 'EnemyBar.SafePointer must read the native pointer (Il2Cpp Pointer), not the species id.'
    }
    $match = @($bar.Methods | Where-Object { $_.Name -eq 'IsFocusedObject' -and $_.HasBody })
    if ($match.Count -ne 1) { throw 'EnemyBar.IsFocusedObject must exist exactly once with a body.' }
    $matchIl = @($match[0].Body.Instructions)
    if ((Find-FieldIndices $matchIl 'HawChow.GTFOKillFeed.EnemyBar' '_lastTargetPointer').Count -lt 1 -or
        (Find-FieldIndices $matchIl 'HawChow.GTFOKillFeed.EnemyBar' '_targetId').Count -lt 1) {
        throw "EnemyBar.IsFocusedObject must match on BOTH the native pointer (_lastTargetPointer) and the instance id (_targetId). IL: $(Show $matchIl)"
    }
    # The freeze must capture the rect the player actually saw and drop the weakspot/stagger claims of a living enemy.
    $freeze = @($bar.Methods | Where-Object { $_.Name -eq 'FreezeDeath' -and $_.HasBody })
    if ($freeze.Count -ne 1) { throw 'EnemyBar.FreezeDeath must exist exactly once with a body.' }
    $freezeIl = @($freeze[0].Body.Instructions)
    foreach ($frozenStore in @('_deathBarX', '_deathBarY', '_deathBarWidth', '_deathBarHeight')) {
        if ((Count-FieldStore $freezeIl 'HawChow.GTFOKillFeed.EnemyBar' $frozenStore) -lt 1) {
            throw "EnemyBar.FreezeDeath must store the frozen rect field $frozenStore (the frame the player last saw). IL: $(Show $freezeIl)"
        }
    }
    foreach ($clearedStore in @('_labelStagger', '_labelPart')) {
        if ((Count-FieldStore $freezeIl 'HawChow.GTFOKillFeed.EnemyBar' $clearedStore) -lt 1) {
            throw "EnemyBar.FreezeDeath must clear ${clearedStore}: a dead enemy keeps no weakspot note and no stagger claim."
        }
    }
    # The printed distance is the LOCAL PLAYER -> ENEMY straight line (the same pair KillTracker uses), not the ray hit.
    $focus = $module.GetType('HawChow.GTFOKillFeed.EnemyFocus')
    if ($null -eq $focus) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.EnemyFocus.' }
    $focusUpdate = @($focus.Methods | Where-Object { $_.Name -eq 'Update' -and $_.HasBody })
    if ($focusUpdate.Count -ne 1) { throw 'EnemyFocus.Update must exist exactly once with a body.' }
    $focusUpdateIl = @($focusUpdate[0].Body.Instructions)
    if ((Find-CallIndices $focusUpdateIl 'UnityEngine.Vector3' 'Distance').Count -lt 1) {
        throw "EnemyFocus must compute PlayerDistance with Vector3.Distance between the local player and the enemy. IL: $(Show $focusUpdateIl)"
    }
    if ((Find-CallIndices $focusUpdateIl 'HawChow.GTFOKillFeed.BarPolicy' 'MaxDistance').Count -eq 0) {
        throw 'EnemyFocus.Update must keep gating the focus range through BarPolicy.MaxDistance.'
    }
    foreach ($deathConst in @(@{ Name = 'DeathHoldSeconds'; Value = 0.3 }, @{ Name = 'DeathFadeSeconds'; Value = 0.15 })) {
        $constValue = Get-ConstSingle 'HawChow.GTFOKillFeed.BarPolicy' $deathConst.Name
        if ([Math]::Abs($constValue - $deathConst.Value) -gt 0.0001) {
            throw "BarPolicy.$($deathConst.Name) must be $($deathConst.Value) seconds; found $constValue."
        }
    }

    # ---- 1.2.38b: the column is placed against the projected SILHOUETTE, not the head point -------------------------
    # A head point has no width: the rejected screenshot was a side column standing on a shoulder after the code had
    # "measured" only the head. These gates pin the contour pipeline and, just as important, its refusals.
    $barPolicyType = $module.GetType('HawChow.GTFOKillFeed.BarPolicy')
    $boxType = $barPolicyType.NestedTypes | Where-Object { $_.Name -eq 'ScreenBox' }
    if ($null -eq $boxType) { throw 'BarPolicy must keep the nested ScreenBox (the projected silhouette rectangle).' }
    foreach ($boxField in @('Left', 'Top', 'Right', 'Bottom')) {
        if ($null -eq ($boxType.Fields | Where-Object { $_.Name -eq $boxField -and $_.FieldType.FullName -eq 'System.Single' -and -not $_.IsStatic })) {
            throw "BarPolicy.ScreenBox must keep the float $boxField field."
        }
    }
    if ($null -eq ($boxType.Fields | Where-Object { $_.Name -eq 'Trusted' -and $_.FieldType.FullName -eq 'System.Boolean' })) {
        throw 'BarPolicy.ScreenBox must keep the Trusted flag: a head-point fallback may not produce a side placement.'
    }
    $place = @($barPolicyType.Methods | Where-Object { $_.Name -eq 'PlaceBlock' -and $_.HasBody })
    if ($place.Count -ne 1) { throw 'BarPolicy.PlaceBlock must exist exactly once with a body.' }
    if ($place[0].Parameters.Count -ne 9 -or
        $place[0].Parameters[1].ParameterType.FullName -ne 'HawChow.GTFOKillFeed.BarPolicy/ScreenBox') {
        throw "BarPolicy.PlaceBlock must take (previous, ScreenBox, width, rows, screenWidth, screenHeight, min, max, offset); found $($place[0].Parameters.Count) parameters, #1=$($place[0].Parameters[1].ParameterType.FullName)."
    }
    $above = @($barPolicyType.Methods | Where-Object { $_.Name -eq 'TryAbovePlace' -and $_.HasBody })
    $placeIl = @($place[0].Body.Instructions)
    if ($above.Count -ne 1) { throw 'BarPolicy.TryAbovePlace must exist exactly once with a body.' }
    $aboveIl = @($above[0].Body.Instructions)
    if ((Find-FieldIndices $aboveIl 'HawChow.GTFOKillFeed.BarPolicy/ScreenBox' 'Top').Count -lt 1) {
        throw "BarPolicy.TryAbovePlace must hang the column off ScreenBox.Top (the projected silhouette top). IL: $(Show $aboveIl)"
    }
    if ((Find-CallIndices $aboveIl 'HawChow.GTFOKillFeed.BarPolicy' 'AcceptsAbove').Count -lt 1) {
        throw "BarPolicy.TryAbovePlace must validate the FINAL rect through BarPolicy.AcceptsAbove (no bound may be skipped). IL: $(Show $aboveIl)"
    }
    $accepts = @($barPolicyType.Methods | Where-Object { $_.Name -eq 'AcceptsAbove' -and $_.HasBody })
    if ($accepts.Count -ne 1) { throw 'BarPolicy.AcceptsAbove must exist exactly once with a body.' }
    $acceptsIl = @($accepts[0].Body.Instructions)
    if ((Find-CallIndices $acceptsIl 'HawChow.GTFOKillFeed.BarPolicy' 'RectsOverlap').Count -lt 2) {
        throw "BarPolicy.AcceptsAbove must test BOTH the silhouette and the reticle keep-out square (2 overlaps). IL: $(Show $acceptsIl)"
    }
    # MaxScreenFraction may not be a dead parameter again: the band needs its min AND its max clamp.
    if ((Find-CallIndices $placeIl 'HawChow.GTFOKillFeed.FeedbackPolicy' 'Clamp').Count -lt 2) {
        throw "BarPolicy.PlaceBlock must derive BOTH band edges (minFraction and maxFraction), not just the top. IL: $(Show $placeIl)"
    }
    $side = @($barPolicyType.Methods | Where-Object { $_.Name -eq 'TrySidePlace' -and $_.HasBody })
    $sideIl = @($side[0].Body.Instructions)
    if ((Find-FieldIndices $sideIl 'HawChow.GTFOKillFeed.BarPolicy/ScreenBox' 'Right').Count -lt 1 -or
        (Find-FieldIndices $sideIl 'HawChow.GTFOKillFeed.BarPolicy/ScreenBox' 'Left').Count -lt 1) {
        throw "BarPolicy.TrySidePlace must start at the silhouette edge (ScreenBox.Left/Right), never at a head point. IL: $(Show $sideIl)"
    }
    if ((Find-CallIndices $sideIl 'HawChow.GTFOKillFeed.BarPolicy' 'RectsOverlap').Count -lt 1) {
        throw "BarPolicy.TrySidePlace must dodge the reticle through BarPolicy.RectsOverlap. IL: $(Show $sideIl)"
    }
    # EnemyFocus projects the contour, and EnemyBar feeds THAT box - or the explicit head-point fallback - to PlaceBlock.
    $focusType = $module.GetType('HawChow.GTFOKillFeed.EnemyFocus')
    if ($null -eq $focusType) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.EnemyFocus.' }
    $screenBoxMethod = @($focusType.Methods | Where-Object { $_.Name -eq 'TryGetScreenBox' -and $_.HasBody })
    if ($screenBoxMethod.Count -ne 1) { throw 'EnemyFocus.TryGetScreenBox must exist exactly once with a body.' }
    if ($screenBoxMethod[0].Parameters.Count -ne 4) {
        throw "EnemyFocus.TryGetScreenBox must take (enemy, camera, headOffsetMetres, out box) so HeadOffset keeps its meaning; found $($screenBoxMethod[0].Parameters.Count) parameters."
    }
    $screenBoxIl = @($screenBoxMethod[0].Body.Instructions)
    if ((Find-CallIndices $screenBoxIl 'UnityEngine.Camera' 'WorldToScreenPoint').Count -lt 1) {
        throw "EnemyFocus.TryGetScreenBox must project the measured silhouette with Camera.WorldToScreenPoint. IL: $(Show $screenBoxIl)"
    }
    # The contour is LOCAL and re-posed every frame: no 0.35 s world-AABB lag on a moving or turning target.
    if ((Find-CallIndices $screenBoxIl 'UnityEngine.Transform' 'TransformPoint').Count -lt 1) {
        throw "EnemyFocus.TryGetScreenBox must transform the cached LOCAL contour with the CURRENT root pose every frame. IL: $(Show $screenBoxIl)"
    }
    $measure = @($focusType.Methods | Where-Object { $_.Name -eq 'MeasureLocalBounds' -and $_.HasBody })
    if ($measure.Count -ne 1) { throw 'EnemyFocus.MeasureLocalBounds must exist exactly once with a body.' }
    $measureIl = @($measure[0].Body.Instructions)
    if ((Find-CallIndices $measureIl 'UnityEngine.Collider' 'get_bounds').Count -lt 1) {
        throw "EnemyFocus.MeasureLocalBounds must union Collider.bounds (the target's real footprint). IL: $(Show $measureIl)"
    }
    if ((Find-CallIndices $measureIl 'UnityEngine.Transform' 'InverseTransformPoint').Count -lt 1) {
        throw "EnemyFocus.MeasureLocalBounds must express the union in ROOT-LOCAL space. IL: $(Show $measureIl)"
    }
    if ((Find-CallIndices $measureIl 'UnityEngine.Collider' 'get_isTrigger').Count -lt 1) {
        throw "EnemyFocus.MeasureLocalBounds must tell a proximity trigger from a damage collider. IL: $(Show $measureIl)"
    }
    if (@($focusType.Methods | Where-Object { $_.Name -eq 'InvalidateSilhouette' -and $_.HasBody }).Count -ne 1) {
        throw 'EnemyFocus.InvalidateSilhouette must exist exactly once with a body (Setup/Despawn invalidation).'
    }
    $layout = @($bar.Methods | Where-Object { $_.Name -eq 'TryResolveLayout' -and $_.HasBody })
    if ($layout.Count -ne 1) { throw 'EnemyBar.TryResolveLayout must exist exactly once with a body.' }
    $layoutIl = @($layout[0].Body.Instructions)
    if ((Find-CallIndices $layoutIl 'HawChow.GTFOKillFeed.EnemyFocus' 'TryGetScreenBox').Count -ne 1) {
        throw "EnemyBar.TryResolveLayout must ask EnemyFocus.TryGetScreenBox for the contour exactly once. IL: $(Show $layoutIl)"
    }
    if ((Find-CallIndices $layoutIl 'HawChow.GTFOKillFeed.BarPolicy' 'HeadPointBox').Count -ne 1) {
        throw "EnemyBar.TryResolveLayout must fall back to BarPolicy.HeadPointBox exactly once (never to a bare head point). IL: $(Show $layoutIl)"
    }
    if ((Find-CallIndices $layoutIl 'HawChow.GTFOKillFeed.BarPolicy' 'PlaceBlock').Count -ne 1) {
        throw "EnemyBar.TryResolveLayout must place the column through BarPolicy.PlaceBlock exactly once. IL: $(Show $layoutIl)"
    }
    # Every frame where the column could not be placed must also stop being freezable - through ONE entry point.
    if ((Find-CallIndices $layoutIl 'HawChow.GTFOKillFeed.EnemyBar' 'UnusableFrame').Count -lt 3) {
        throw "EnemyBar.TryResolveLayout must route every unusable frame through UnusableFrame (no camera, no head point, behind the camera, Hidden, an exception). IL: $(Show $layoutIl)"
    }
    $unusable = @($bar.Methods | Where-Object { $_.Name -eq 'UnusableFrame' -and $_.HasBody })
    if ($unusable.Count -ne 1 -or
        (Find-CallIndices @($unusable[0].Body.Instructions) 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDrawnFrame').Count -ne 1) {
        throw 'EnemyBar.UnusableFrame must exist exactly once and drop the drawn-frame record: a death after it may never freeze an older position.'
    }
    $unusableIl = @($unusable[0].Body.Instructions)
    # One drawn-frame record, cleared by every path that stops being on screen. A later death may never freeze a stale rect.
    $clearDrawn = @($bar.Methods | Where-Object { $_.Name -eq 'ClearDrawnFrame' -and $_.HasBody })
    if ($clearDrawn.Count -ne 1) { throw 'EnemyBar.ClearDrawnFrame must exist exactly once with a body.' }
    $clearDrawnIl = @($clearDrawn[0].Body.Instructions)
    if ((Count-FieldStore $clearDrawnIl 'HawChow.GTFOKillFeed.EnemyBar' '_lastBarWidth') -lt 1 -or
        (Find-CallIndices $clearDrawnIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'ClearDrawn').Count -ne 1) {
        throw "EnemyBar.ClearDrawnFrame must clear the cached rect AND the drawn identity in BarPolicy.FreezeBook."
    }
    $reused = @($bar.Methods | Where-Object { $_.Name -eq 'ReusedObject' -and $_.HasBody })
    if ($reused.Count -ne 1) { throw 'EnemyBar.ReusedObject must exist exactly once with a body.' }
    $reusedIl = @($reused[0].Body.Instructions)
    $dropMethod = @($bar.Methods | Where-Object { $_.Name -eq 'Drop' -and $_.HasBody })
    if ($dropMethod.Count -ne 1) { throw 'EnemyBar.Drop must exist exactly once with a body.' }
    $dropIlLocal = @($dropMethod[0].Body.Instructions)
    $focusLostMethod = @($bar.Methods | Where-Object { $_.Name -eq 'FocusLost' -and $_.HasBody })
    if ($focusLostMethod.Count -ne 1) { throw 'EnemyBar.FocusLost must exist exactly once with a body.' }
    $focusLostIlLocal = @($focusLostMethod[0].Body.Instructions)
    $forgetMethod = @($bar.Methods | Where-Object { $_.Name -eq 'ForgetFocus' -and $_.HasBody })
    if ($forgetMethod.Count -ne 1) { throw 'EnemyBar.ForgetFocus must exist exactly once with a body.' }
    $forgetIl = @($forgetMethod[0].Body.Instructions)
    foreach ($caller in @(@{ Name = 'Tick'; Il = $tickIl }, @{ Name = 'Drop'; Il = $dropIlLocal },
        @{ Name = 'ForgetFocus'; Il = $forgetIl }, @{ Name = 'UnusableFrame'; Il = $unusableIl },
        @{ Name = 'ReusedObject'; Il = $reusedIl })) {
        if ((Find-CallIndices $caller.Il 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDrawnFrame').Count -lt 1) {
            throw "EnemyBar.$($caller.Name) must clear the drawn-frame record (a stale position may never be frozen)."
        }
    }
    # A despawn also drops the live-loss replay of that object, and Setup/Despawn invalidate the measured contour.
    if ((Count-FieldStore $forgetIl 'HawChow.GTFOKillFeed.EnemyBar' '_lostFor') -lt 1 -or
        (Count-FieldStore $forgetIl 'HawChow.GTFOKillFeed.EnemyBar' '_anchorX') -lt 1) {
        throw "EnemyBar.ForgetFocus must drop the loss replay (no old fade may run for a recycled enemy). IL: $(Show $forgetIl)"
    }
    foreach ($invalidator in @($focusLostIlLocal, $reusedIl)) {
        if ((Find-CallIndices $invalidator 'HawChow.GTFOKillFeed.EnemyFocus' 'InvalidateSilhouette').Count -lt 1) {
            throw 'EnemyBar.FocusLost and EnemyBar.ReusedObject must invalidate the measured contour.'
        }
    }
    $measureColumn = @($bar.Methods | Where-Object { $_.Name -eq 'MeasureColumn' -and $_.HasBody })
    if ($measureColumn.Count -ne 1) { throw 'EnemyBar.MeasureColumn must exist exactly once with a body.' }
    if ((Find-CallIndices @($measureColumn[0].Body.Instructions) 'HawChow.GTFOKillFeed.BarPolicy' 'JoinedWidth').Count -lt 2) {
        throw 'Fit the combined name and health width before placing the status row.'
    }
    if ((Find-CallIndices @($measureColumn[0].Body.Instructions) 'HawChow.GTFOKillFeed.BarPolicy' 'ColumnWidth').Count -ne 1) {
        throw 'EnemyBar.MeasureColumn must build the footprint through BarPolicy.ColumnWidth exactly once.'
    }
    if ((Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.EnemyBar' 'MeasureColumn').Count -lt 1) {
        throw "EnemyBar.Draw must measure the column before it places it. IL: $(Show $drawIl)"
    }
    # OnSetup and OnDespawn have DIFFERENT jobs: a reuse may drop a frozen frame, a despawn may not.
    $onSetup = @($bar.Methods | Where-Object { $_.Name -eq 'OnSetup' -and $_.HasBody })
    $onDespawn = @($bar.Methods | Where-Object { $_.Name -eq 'OnDespawn' -and $_.HasBody })
    if ($onSetup.Count -ne 1 -or $onDespawn.Count -ne 1) { throw 'EnemyBar.OnSetup/OnDespawn must exist exactly once each.' }
    if ((Find-CallIndices @($onSetup[0].Body.Instructions) 'HawChow.GTFOKillFeed.EnemyBar' 'ReusedObject').Count -ne 1) {
        throw 'EnemyBar.OnSetup must treat a spawn as a NEW GENERATION (ReusedObject).'
    }
    if ((Find-CallIndices @($onDespawn[0].Body.Instructions) 'HawChow.GTFOKillFeed.EnemyBar' 'FocusLost').Count -ne 1) {
        throw 'EnemyBar.OnDespawn must only drop the focus cache (FocusLost).'
    }
    $focusLost = @($bar.Methods | Where-Object { $_.Name -eq 'FocusLost' -and $_.HasBody })
    if ($focusLost.Count -ne 1) { throw 'EnemyBar.FocusLost must exist exactly once with a body.' }
    $focusLostIl = @($focusLost[0].Body.Instructions)
    foreach ($focusSide in @($focusLostIl, $forgetIl)) {
        if ((Find-CallIndices $focusSide 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDeath').Count -ne 0) {
            throw 'EnemyBar.FocusLost/ForgetFocus must NOT clear the frozen kill frame: a despawn on the death frame still has to play out.'
        }
        foreach ($deathField in @('_deathAt', '_deathBarX', '_labelName')) {
            if ((Count-FieldStore $focusSide 'HawChow.GTFOKillFeed.EnemyBar' $deathField) -ne 0) {
                throw "EnemyBar.FocusLost/ForgetFocus must not write $deathField (the frozen frame is pure data owned by the freeze)."
            }
        }
    }
    if ((Find-CallIndices $focusLostIl 'HawChow.GTFOKillFeed.EnemyBar' 'ForgetFocus').Count -ne 1) {
        throw "EnemyBar.FocusLost must hand the focus cache to ForgetFocus exactly once. IL: $(Show $focusLostIl)"
    }
    if ((Find-CallIndices $forgetIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'KeepsFrozenFrameOnFocusLoss').Count -ne 1) {
        throw "EnemyBar.ForgetFocus must ask the book whether the frozen frame belongs to THIS object before it wipes the text. IL: $(Show $forgetIl)"
    }
    if ((Find-FieldIndices $forgetIl 'HawChow.GTFOKillFeed.EnemyBar' '_lastTargetPointer').Count -lt 1) {
        throw "EnemyBar.ForgetFocus must clear the focus cache (_lastTargetPointer) so the same pointer cannot be resurrected. IL: $(Show $forgetIl)"
    }
    # A duplicate death callback may never extend the freeze: _deathAt is written once, in FreezeDeath only.
    if ((Count-FieldStore $deathIl 'HawChow.GTFOKillFeed.EnemyBar' '_deathAt') -ne 0 -or
        (Count-FieldStore $freezeIl 'HawChow.GTFOKillFeed.EnemyBar' '_deathAt') -ne 1) {
        throw 'EnemyBar must write _deathAt exactly once, inside FreezeDeath: a repeated OnDeath may not restart the hold.'
    }


    # ---- 1.2.38c: one identity rule, one drawn frame, no stale revival ---------------------------------------------
    $focused = @($bar.Methods | Where-Object { $_.Name -eq 'IsFocusedObject' -and $_.HasBody })
    if ($focused.Count -ne 1) { throw 'EnemyBar.IsFocusedObject must exist exactly once with a body.' }
    $focusedIl = @($focused[0].Body.Instructions)
    if ((Find-CallIndices $focusedIl 'HawChow.GTFOKillFeed.BarPolicy' 'SameIdentity').Count -ne 1) {
        throw "EnemyBar.IsFocusedObject must decide identity through BarPolicy.SameIdentity exactly once. IL: $(Show $focusedIl)"
    }
    if ((Find-FieldIndices $focusedIl 'HawChow.GTFOKillFeed.EnemyBar' '_lastTargetPointer').Count -lt 1 -or
        (Find-FieldIndices $focusedIl 'HawChow.GTFOKillFeed.EnemyBar' '_targetId').Count -lt 1) {
        throw "EnemyBar.IsFocusedObject must hand BOTH recorded halves (pointer and instance id) to the identity rule. IL: $(Show $focusedIl)"
    }
    # FreezeDeath refuses when this object never drew a frame, and it decides BEFORE writing any state.
    $freezeCalls = Find-CallIndices $freezeIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'TryBeginFreeze'
    if ($freezeCalls.Count -ne 1) {
        throw "EnemyBar.FreezeDeath must take the freeze decision from BarPolicy.FreezeBook.TryBeginFreeze exactly once. IL: $(Show $freezeIl)"
    }
    $firstFrozenStore = -1
    for ($i = 0; $i -lt $freezeIl.Count; $i++) {
        $storeOp = $freezeIl[$i].OpCode.Name
        $storeOperand = $freezeIl[$i].Operand
        if (($storeOp -eq 'stsfld' -or $storeOp -eq 'stfld') -and $storeOperand -is [Mono.Cecil.FieldReference] -and
            $storeOperand.Name -eq '_deathAt' -and
            $null -ne $storeOperand.DeclaringType -and
            $storeOperand.DeclaringType.FullName -eq 'HawChow.GTFOKillFeed.EnemyBar') {
            $firstFrozenStore = $i
            break
        }
    }
    if ($firstFrozenStore -lt 0 -or $freezeCalls[0] -ge $firstFrozenStore) {
        throw "EnemyBar.FreezeDeath must refuse through FreezeBook.TryBeginFreeze BEFORE it writes any frozen state. IL: $(Show $freezeIl)"
    }
    # Drop takes the frozen frame with it: HUD off or an exception may never leave a death frame on screen.
    $drop = @($bar.Methods | Where-Object { $_.Name -eq 'Drop' -and $_.HasBody })
    if ($drop.Count -ne 1) { throw 'EnemyBar.Drop must exist exactly once with a body.' }
    $dropIl = @($drop[0].Body.Instructions)
    if ((Find-CallIndices $dropIl 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDeath').Count -ne 1) {
        throw "EnemyBar.Drop must clear the frozen kill frame. IL: $(Show $dropIl)"
    }
    if ((Find-CallIndices $dropIl 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDrawnFrame').Count -lt 1) {
        throw "EnemyBar.Drop must also drop the drawn-frame record. IL: $(Show $dropIl)"
    }
    # The drawn rect is recorded WITH the object that produced it, and a target switch invalidates it.
    $recordDrawn = Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'RecordDrawn'
    if ($recordDrawn.Count -ne 1) {
        throw "EnemyBar.Draw must record the object that produced the drawn frame through FreezeBook.RecordDrawn exactly once. IL: $(Show $drawIl)"
    }
    if ($recordDrawn[0] -le $drawLabel[0] -or $recordDrawn[0] -le $drawRow[0]) {
        throw "EnemyBar.Draw must record the drawn frame only AFTER DrawLabel and DrawStaggerRow: a frame that never painted may not authorise a freeze. IL: $(Show $drawIl)"
    }
    if ((Find-CallIndices $tickIl 'HawChow.GTFOKillFeed.EnemyBar' 'ClearDrawnFrame').Count -lt 1) {
        throw "EnemyBar.Tick must invalidate the drawn-frame record on a target switch and after the fade. IL: $(Show $tickIl)"
    }
    foreach ($requiredMethod2 in @('SameIdentity', 'CanFreezeDrawn')) {
        if (@($barPolicyType.Methods | Where-Object { $_.Name -eq $requiredMethod2 -and $_.HasBody }).Count -ne 1) {
            throw "BarPolicy.$requiredMethod2 must exist exactly once with a body."
        }
    }
    # 1.2.38g: the drawn-frame / frozen-frame bookkeeping is ONE pure state machine, not five booleans spread over the
    # static state of EnemyBar. The gates below pin the machine, its one identity rule, and the fact that the old loose
    # fields are gone for good.
    $bookType = $barPolicyType.NestedTypes | Where-Object { $_.Name -eq 'FreezeBook' }
    if ($null -eq $bookType) {
        throw 'BarPolicy must keep the nested FreezeBook: which object drew the last frame and which object owns a frozen frame is one decision.'
    }
    foreach ($bookMethod in @('RecordDrawn', 'ClearDrawn', 'TryBeginFreeze', 'ClearFreeze', 'IsFrozenOwner',
        'ReleasesOnSetup', 'KeepsFrozenFrameOnFocusLoss')) {
        if (@($bookType.Methods | Where-Object { $_.Name -eq $bookMethod -and $_.HasBody }).Count -ne 1) {
            throw "BarPolicy.FreezeBook.$bookMethod must exist exactly once with a body."
        }
    }
    $begin = @($bookType.Methods | Where-Object { $_.Name -eq 'TryBeginFreeze' -and $_.HasBody })
    if ((Find-CallIndices @($begin[0].Body.Instructions) 'HawChow.GTFOKillFeed.BarPolicy' 'CanFreezeDrawn').Count -ne 1) {
        throw 'BarPolicy.FreezeBook.TryBeginFreeze must decide through BarPolicy.CanFreezeDrawn exactly once: one identity rule for every freeze.'
    }
    foreach ($deadField in @('_deathActive', '_deathPointer', '_deathInstanceId', '_drawnPointer', '_drawnId')) {
        if ($null -ne ($bar.Fields | Where-Object { $_.Name -eq $deadField })) {
            throw "EnemyBar.$deadField must stay gone: the drawn and frozen identities live in BarPolicy.FreezeBook."
        }
    }
    if ((Find-CallIndices $reusedIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'ReleasesOnSetup').Count -ne 1) {
        throw 'EnemyBar.ReusedObject must ask the book whether this Setup is OUR object (ReleasesOnSetup) before it clears anything: a different enemy spawning may not cut the current kill frame.'
    }
    if ((Find-CallIndices $drawIl 'HawChow.GTFOKillFeed.BarPolicy/FreezeBook' 'RecordDrawn').Count -ne 1) {
        throw "EnemyBar.Draw must record the object that produced the drawn frame through FreezeBook.RecordDrawn exactly once. IL: $(Show $drawIl)"
    }
    # ---- ReadStagger: game facts only, no invented scaling or body-part guess ------------------------------------
    $read = @($bar.Methods | Where-Object { $_.Name -eq 'ReadStagger' -and $_.HasBody })
    if ($read.Count -ne 1) { throw 'EnemyBar.ReadStagger must exist exactly once with a body.' }
    $readIl = @($read[0].Body.Instructions)
    foreach ($required in @(
        @{ Declaring = 'Dam_EnemyDamageLimb'; Name = 'get_m_destruction' },
        @{ Declaring = 'CharacterDestruction.CD_CharacterDestructionCollider'; Name = 'HasDestruction' },
        @{ Declaring = 'CharacterDestruction.CD_CharacterDestructionCollider'; Name = 'get_m_bodyPart' },
        @{ Declaring = 'Dam_EnemyDamageLimb'; Name = 'get_IsDestroyed' },
        @{ Declaring = 'Dam_EnemyDamageLimb'; Name = 'get_m_healthMax' },
        @{ Declaring = 'Enemies.EnemyAgent'; Name = 'get_m_headLimb' },
        @{ Declaring = 'Enemies.EnemyAgent'; Name = 'get_EnemyBalancingData' },
        @{ Declaring = 'GameData.HealthData'; Name = 'get_DamageUntilHitreact' },
        @{ Declaring = 'GameData.HealthData'; Name = 'get_HitreactOnLimbDestruction' }
    )) {
        if ((Find-CallIndices $readIl $required.Declaring $required.Name).Count -lt 1) {
            throw "EnemyBar.ReadStagger must read $($required.Declaring).$($required.Name). IL: $(Show $readIl)"
        }
    }
    if ((Find-CallIndices $readIl 'CharacterDestruction.CD_CharacterDestructionCollider' 'get_m_bodyPart').Count -ne 1) {
        throw "EnemyBar.ReadStagger must read the anatomical m_bodyPart exactly once per limb. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy' 'BodyGroup').Count -ne 1) {
        throw "EnemyBar.ReadStagger must classify the part through BarPolicy.BodyGroup exactly once. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy/StaggerGroupBuilder' 'Add').Count -ne 2 -or
        (Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy/StaggerGroupBuilder' 'Build').Count -ne 2) {
        throw "EnemyBar.ReadStagger must aggregate the limb and torso groups through StaggerGroupBuilder.Add/Build (2 each). IL: $(Show $readIl)"
    }
    # eLimbDamageType only means Normal/Weakspot/Armor and is never a body part.
    if ((Find-CallIndices $readIl 'Dam_EnemyDamageLimb' 'get_m_type').Count -ne 0) {
        throw 'EnemyBar.ReadStagger must never classify a body part from Dam_EnemyDamageLimb.m_type (eLimbDamageType).'
    }
    # 1.2.25: the normal item is the game-proven THRESHOLD itself (HealthData.DamageUntilHitreact). The live accumulator
    # must NOT be read here any more: subtracting it would print a remaining amount, and it is still required - but only
    # by the real-hit green digits (1.2.24), which is a different question with its own read path.
    if ((Find-CallIndices $readIl 'Dam_EnemyDamageBase' 'get_m_damBuildToHitreact').Count -ne 0) {
        throw "EnemyBar.ReadStagger must not read Dam_EnemyDamageBase.m_damBuildToHitreact: the row shows the theoretical maximum, never a remaining amount. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'Dam_EnemyDamageLimb' 'get_m_health').Count -ne 0) {
        throw "EnemyBar.ReadStagger must not read the CURRENT limb durability (m_health): only the fixed capacity is a threshold. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy' 'StaggerRemaining').Count -ne 0) {
        throw "EnemyBar.ReadStagger must not call a remaining/threshold-minus-accumulator helper. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy' 'IsUsableThreshold').Count -ne 1) {
        throw "EnemyBar.ReadStagger must accept the normal threshold through BarPolicy.IsUsableThreshold exactly once. IL: $(Show $readIl)"
    }
    if ((Find-CallIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy' 'LimbBreakIsHitreact').Count -ne 1) {
        throw "EnemyBar.ReadStagger must gate the part items on the game's own limb-destruction hitreact switch through BarPolicy.LimbBreakIsHitreact exactly once. IL: $(Show $readIl)"
    }
    $removedGuess = @($barPolicy.Methods | Where-Object { $_.Name -eq 'NormalHitreactIsDamage' })
    if ($removedGuess.Count -ne 0) {
        throw 'BarPolicy.NormalHitreactIsDamage (the removed magnitude guess) must not exist any more.'
    }
    if ((Find-CallIndices $readIl 'GameData.HealthData' 'get_HealthMax').Count -ne 0) {
        throw 'EnemyBar.ReadStagger must not gate the normal threshold on HealthMax: the unit is proven by the native formula.'
    }
    if ((Find-FieldIndices $readIl 'HawChow.GTFOKillFeed.BarPolicy' 'CfoamImmuneTolerance').Count -ne 0) {
        throw 'EnemyBar.ReadStagger must never reuse the C-Foam immune sentinel for the stagger row.'
    }
    $partBudget = $bar.Fields | Where-Object { $_.Name -eq 'LogStaggerPartBudget' -and $_.FieldType.FullName -eq 'HawChow.GTFOKillFeed.DiagnosticBudget' }
    if ($null -eq $partBudget) {
        throw 'EnemyBar must keep a separate LogStaggerPartBudget so an unknown part cannot silence the normal-hitreact evidence.'
    }
    if ((Find-FieldIndices $readIl 'HawChow.GTFOKillFeed.EnemyBar' 'LogStaggerPartBudget').Count -lt 1) {
        throw "EnemyBar.ReadStagger must report an ungrouped/unknown part through its own bounded budget. IL: $(Show $readIl)"
    }

    # ---- Installed interop really defines the fields and values the classification uses ---------------------------
    $interop = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Resolve-Path -LiteralPath $modulesPath).Path)
    $interopModule = $interop.MainModule
    $partEnum = $interopModule.GetType('CharacterDestruction.CD_BodypartType')
    if ($null -eq $partEnum -or -not $partEnum.IsEnum) {
        throw 'Installed interop is missing the CharacterDestruction.CD_BodypartType enum.'
    }
    function Get-InteropEnumValue($enumType, [string]$name) {
        $field = $enumType.Fields | Where-Object { $_.Name -eq $name -and $_.HasConstant }
        if ($null -eq $field) { throw "Interop enum $($enumType.FullName) is missing $name." }
        return [int]$field.Constant
    }
    function Get-PluginConstInt([string]$typeName, [string]$fieldName) {
        $type = $module.GetType($typeName)
        if ($null -eq $type) { throw "Compiled plugin is missing $typeName." }
        $field = $type.Fields | Where-Object { $_.Name -eq $fieldName -and $_.HasConstant }
        if ($null -eq $field) { throw "Missing compile-time constant $typeName.$fieldName." }
        return [int]$field.Constant
    }
    $expectedParts = [ordered]@{
        'Unspecified'   = 0
        'Head'          = 1
        'ArmUpperRight' = 2
        'ArmLowerRight' = 3
        'ArmUpperLeft'  = 4
        'ArmLowerLeft'  = 5
        'Chest'         = 6
        'Stomach'       = 7
        'Hips'          = 8
        'LegUpperRight' = 9
        'LegLowerRight' = 10
        'LegUpperLeft'  = 11
        'LegLowerLeft'  = 12
    }
    foreach ($name in $expectedParts.Keys) {
        $interopValue = Get-InteropEnumValue $partEnum $name
        if ($interopValue -ne $expectedParts[$name]) {
            throw "Interop CD_BodypartType.$name is $interopValue, expected $($expectedParts[$name])."
        }
        $pluginValue = Get-PluginConstInt 'HawChow.GTFOKillFeed.BarPolicy' ('Part' + $name)
        if ($pluginValue -ne $interopValue) {
            throw "BarPolicy.Part$name ($pluginValue) does not match the installed interop value ($interopValue)."
        }
    }
    foreach ($absentName in @('Back', 'Waist')) {
        if (@($partEnum.Fields | Where-Object { $_.Name -eq $absentName }).Count -ne 0) {
            throw "Interop CD_BodypartType unexpectedly has $absentName; the mapping must be reviewed before using it."
        }
    }
    $collider = $interopModule.GetType('CharacterDestruction.CD_CharacterDestructionCollider')
    if ($null -eq $collider) { throw 'Installed interop is missing CharacterDestruction.CD_CharacterDestructionCollider.' }
    $bodyPartProperty = $collider.Properties | Where-Object { $_.Name -eq 'm_bodyPart' }
    if ($null -eq $bodyPartProperty -or $bodyPartProperty.PropertyType.FullName -ne 'CharacterDestruction.CD_BodypartType') {
        throw 'CD_CharacterDestructionCollider.m_bodyPart must be the CharacterDestruction.CD_BodypartType property.'
    }
    $limb = $interopModule.GetType('Dam_EnemyDamageLimb')
    if ($null -eq $limb) { throw 'Installed interop is missing Dam_EnemyDamageLimb.' }
    foreach ($expected in @(
        @{ Name = 'm_destruction'; Type = 'CharacterDestruction.CD_CharacterDestructionCollider' },
        @{ Name = 'm_health'; Type = 'System.Single' },
        @{ Name = 'm_healthMax'; Type = 'System.Single' }
    )) {
        $property = $limb.Properties | Where-Object { $_.Name -eq $expected.Name }
        if ($null -eq $property -or $property.PropertyType.FullName -ne $expected.Type) {
            throw "Dam_EnemyDamageLimb.$($expected.Name) must be $($expected.Type) in the installed interop."
        }
    }
    $limbTypeEnum = $interopModule.GetType('eLimbDamageType')
    if ($null -eq $limbTypeEnum -or -not $limbTypeEnum.IsEnum) { throw 'Installed interop is missing eLimbDamageType.' }
    if ((Get-InteropEnumValue $limbTypeEnum 'Normal') -ne 0 -or
        (Get-InteropEnumValue $limbTypeEnum 'Weakspot') -ne 1 -or
        (Get-InteropEnumValue $limbTypeEnum 'Armor') -ne 2) {
        throw 'eLimbDamageType must stay Normal=0/Weakspot=1/Armor=2; it is not a body-part enum.'
    }
    # 1.2.25: the limb-destruction hitreact switch the part items are gated on, and the enum values it is compared against.
    $hitreactEnum = $interopModule.GetType('ES_HitreactType')
    if ($null -eq $hitreactEnum -or -not $hitreactEnum.IsEnum) { throw 'Installed interop is missing the ES_HitreactType enum.' }
    $expectedHitreacts = [ordered]@{
        'Unspecified'         = 0
        'None'                = 1
        'Micro'               = 2
        'Light'               = 3
        'Heavy'               = 4
        'ToDeath'             = 5
        'InstantRagdollDeath' = 6
    }
    foreach ($name in $expectedHitreacts.Keys) {
        $interopValue = Get-InteropEnumValue $hitreactEnum $name
        if ($interopValue -ne $expectedHitreacts[$name]) {
            throw "Interop ES_HitreactType.$name is $interopValue, expected $($expectedHitreacts[$name])."
        }
        $pluginValue = Get-PluginConstInt 'HawChow.GTFOKillFeed.BarPolicy' ('Hitreact' + $name)
        if ($pluginValue -ne $interopValue) {
            throw "BarPolicy.Hitreact$name ($pluginValue) does not match the installed interop value ($interopValue)."
        }
    }
    $healthData = $interopModule.GetType('GameData.HealthData')
    if ($null -eq $healthData) { throw 'Installed interop is missing GameData.HealthData.' }
    foreach ($expected in @(
        @{ Name = 'HitreactOnLimbDestruction'; Type = 'ES_HitreactType' },
        @{ Name = 'TryForceHitreactOnLimbDestruction'; Type = 'System.Boolean' },
        @{ Name = 'DamageUntilHitreact'; Type = 'System.Single' }
    )) {
        $property = $healthData.Properties | Where-Object { $_.Name -eq $expected.Name }
        if ($null -eq $property -or $property.PropertyType.FullName -ne $expected.Type) {
            throw "GameData.HealthData.$($expected.Name) must be $($expected.Type) in the installed interop."
        }
    }

    # ---- Selection and clone proof ------------------------------------------------------------------------------
    $feedback = $module.GetType('HawChow.GTFOKillFeed.CorpseFeedback')
    if ($null -eq $feedback) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.CorpseFeedback.' }
    $fadeRenderer = @($feedback.Methods | Where-Object { $_.Name -eq 'FadeRenderer' -and $_.HasBody })
    if ($fadeRenderer.Count -ne 1) { throw 'CorpseFeedback.FadeRenderer must exist exactly once with a body.' }
    $safeInFade = @($feedback.Methods | Where-Object { $_.HasBody -and $_.Name -like 'TrySafe*' })
    if ($safeInFade.Count -lt 1) { throw 'CorpseFeedback must keep its TrySafe* candidate helpers.' }
    $safeIl = @($safeInFade | ForEach-Object { $_.Body.Instructions })
    if ((Find-CallIndices $safeIl 'HawChow.GTFOKillFeed.CorpseFade' 'IsSafeInput').Count -lt 1) {
        throw 'Every corpse fade candidate must be classified through CorpseFade.IsSafeInput before it is offered.'
    }

    $corpseFade = $module.GetType('HawChow.GTFOKillFeed.CorpseFade')
    if ($null -eq $corpseFade) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.CorpseFade.' }
    $isSafe = @($corpseFade.Methods | Where-Object { $_.Name -eq 'IsSafeInput' -and $_.HasBody })
    if ($isSafe.Count -ne 1 -or (Find-CallIndices @($isSafe[0].Body.Instructions) 'HawChow.GTFOKillFeed.CorpseFadePolicy' 'IsHazardous').Count -ne 1) {
        throw 'CorpseFade.IsSafeInput must be exactly the policy classification (CorpseFadePolicy.IsHazardous).'
    }
    $cast = $module.GetType('HawChow.GTFOKillFeed.FadeRendererCast')
    if ($null -eq $cast) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.FadeRendererCast.' }
    $observe = @($cast.Methods | Where-Object { $_.Name -eq 'Observe' -and $_.HasBody })
    if ($observe.Count -ne 1) { throw 'FadeRendererCast.Observe must exist exactly once with a body.' }
    $observeIl = @($observe[0].Body.Instructions)
    if ((Find-CallIndices $observeIl 'UnityEngine.Transform' 'get_childCount').Count -lt 1 -or
        (Find-CallIndices $observeIl 'UnityEngine.Transform' 'GetChild').Count -lt 1) {
        throw "FadeRendererCast.Observe must scan the source's children (Transform.childCount + GetChild), not only the GameObject itself. IL: $(Show $observeIl)"
    }
    $castIl = @()
    foreach ($castMethod in $cast.Methods) { if ($castMethod.HasBody) { $castIl += @($castMethod.Body.Instructions) } }
    if ((Find-TypeMentions $castIl 'ShadowEnemyRenderer').Count -lt 1) {
        throw 'FadeRendererCast must classify the shadow-registration component (ShadowEnemyRenderer) in the Observe path.'
    }
    $scan = @($cast.Methods | Where-Object { $_.Name -eq 'ScanForRegistrations' -and $_.HasBody })
    if ($scan.Count -ne 1) { throw 'FadeRendererCast must keep exactly one bounded subtree scan (ScanForRegistrations).' }
    $scanIl = @($scan[0].Body.Instructions)
    if ((Find-CallIndices $scanIl 'UnityEngine.Transform' 'get_childCount').Count -lt 1 -or
        (Find-CallIndices $scanIl 'UnityEngine.Transform' 'GetChild').Count -lt 1 -or
        (Find-TypeMentions $scanIl 'ShadowEnemyRenderer').Count -lt 1) {
        throw "FadeRendererCast.ScanForRegistrations must walk Transform.childCount/GetChild and test ShadowEnemyRenderer, so an inactive child's registration is found too. IL: $(Show $scanIl)"
    }
    if ((Find-CallIndices $scanIl 'HawChow.GTFOKillFeed.CorpseFadePolicy' 'SubtreeVerdict').Count -lt 1) {
        throw "FadeRendererCast.ScanForRegistrations must decide depth/node budgets through CorpseFadePolicy.SubtreeVerdict. IL: $(Show $scanIl)"
    }
    if ((Find-CallIndices $observeIl 'HawChow.GTFOKillFeed.FadeRendererCast' 'ScanForRegistrations').Count -ne 1) {
        throw "FadeRendererCast.Observe must run the bounded scan exactly once. IL: $(Show $observeIl)"
    }
    $inputType = $module.GetType('HawChow.GTFOKillFeed.CorpseFadeInput')
    if ($null -eq $inputType) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.CorpseFadeInput.' }
    $truncatedField = @($inputType.Fields | Where-Object { $_.Name -eq 'Truncated' -and $_.FieldType.FullName -eq 'System.Boolean' })
    if ($truncatedField.Count -ne 1) { throw 'CorpseFadeInput must keep a single bool Truncated field: an unfinished scan is unproven, not safe.' }
    $hazardType = $module.GetType('HawChow.GTFOKillFeed.CorpseFadeHazard')
    if ($null -eq $hazardType) { throw 'Compiled plugin is missing HawChow.GTFOKillFeed.CorpseFadeHazard.' }
    if (@($hazardType.Fields | Where-Object { $_.Name -eq 'HierarchyUnproven' }).Count -ne 1) {
        throw 'CorpseFadeHazard must keep HierarchyUnproven so a truncated scan is a named refusal.'
    }
    $hazardMethod = @($module.GetType('HawChow.GTFOKillFeed.CorpseFadePolicy').Methods | Where-Object { $_.Name -eq 'Hazard' -and $_.HasBody })
    if ($hazardMethod.Count -ne 1) { throw 'CorpseFadePolicy.Hazard must exist exactly once with a body.' }
    $hazardIl = @($hazardMethod[0].Body.Instructions)
    if ((Find-FieldIndices $hazardIl 'HawChow.GTFOKillFeed.CorpseFadeInput' 'Truncated').Count -ne 1) {
        throw "CorpseFadePolicy.Hazard must consult CorpseFadeInput.Truncated exactly once. IL: $(Show $hazardIl)"
    }
    $tryNative = @($corpseFade.Methods | Where-Object { $_.Name -eq 'TryNative' -and $_.HasBody })
    if ($tryNative.Count -ne 1) { throw 'CorpseFade.TryNative must exist exactly once with a body.' }
    $nativeIl = @($tryNative[0].Body.Instructions)
    if ((Find-CallIndices $nativeIl 'Decay' 'get_m_decayRenderer').Count -ne 1) {
        throw "CorpseFade.TryNative must read Decay.m_decayRenderer exactly once: it proves what Play would start. IL: $(Show $nativeIl)"
    }
    if ((Find-CallIndices $nativeIl 'HawChow.GTFOKillFeed.FadeRendererCast' 'HasLiveCopy').Count -ne 1) {
        throw "CorpseFade.TryNative must refuse a dead existing copy through FadeRendererCast.HasLiveCopy exactly once. IL: $(Show $nativeIl)"
    }
    if ((Find-CallIndices $nativeIl 'Decay' 'Initialize').Count -ne 0) {
        throw 'CorpseFade.TryNative must never Initialize: that is the pooled arm, and it would build a second copy.'
    }

    $summary = "STAGGER_ROW_IL=PASS;DRAW_CALLS=$($drawRow.Count);ROW_PARAMS=$($row[0].Parameters.Count);" +
        'ROW=one-plan(BuildStaggerLayout)+reserved-slot(rows.StaggerY)+per-line-centre;OWN_FONT=1;WRAP=StaggerRows(count-aware);' +
        'CLAMP=StaggerAvailableWidth+StaggerRowLeft;COLOR=BarPolicy.StaggerText*;FOREIGN_CONTENT=0;' +
        'REFRESH=ReadStagger+StaggerLine;STALE=_staggerTargetId+_haveTarget;' +
        'COLUMN=StackRows+PlaceBlock(ScreenBox:above/side/hidden)+reticle-keepout;' +
        'DEATH=OnDeath(pointer+instance)+FreezeDeath(rect+frozen strings)+0.30s/0.15s+FocusLost(keeps frame);' +
        'FREEZE=FreezeBook(RecordDrawn-after-paint+TryBeginFreeze+Setup(other-object-safe)+FocusLoss(keeps-text))+' +
        'UNUSABLE=UnusableFrame(drops-drawn-record);' +
        'PART=m_bodyPart+BodyGroup+m_healthMax(max-only)+HitreactOnLimbDestruction(Micro/Light/Heavy-only);' +
        'NORMAL=DamageUntilHitreact-only(no-accumulator);EMPTY_ITEM=omitted;NUMBER=roundtrip-G;' +
        'DISTANCE=Vector3.Distance(player,enemy);SILHOUETTE=Collider.bounds->8 corners->WorldToScreenPoint;' +
        'SELECT=FadeRenderer->IsSafeInput;' +
        'OBSERVE=subtree(GetChild);TRY_NATIVE=m_decayRenderer+HasLiveCopy(no-Initialize)'
    Write-Host $summary
}
finally {
    if ($null -ne $interop) { $interop.Dispose() }
    $assembly.Dispose()
}
