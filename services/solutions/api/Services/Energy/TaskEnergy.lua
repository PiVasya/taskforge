-- KEYS: user's tasks balance; optional immutable-operation receipt and pending-result index.
-- ARGV: operation, capacity, interval ms, amount, user, operation id, reservation token, kind.
-- All keys are on ONE standalone node-local Redis. A missing receipt never authorizes a refund.
local op = ARGV[1]
local capacity, interval, amount = tonumber(ARGV[2]), tonumber(ARGV[3]), tonumber(ARGV[4])
local user, id, token, kind = ARGV[5], ARGV[6], ARGV[7], ARGV[8]
if not capacity or capacity < 1 or not interval or interval < 1 or not amount or amount < 1 or amount > capacity
    or (op ~= 'status' and op ~= 'reserve' and op ~= 'refund' and op ~= 'settle')
    or (op ~= 'status' and (#KEYS ~= 3 or #user ~= 32 or #id ~= 32 or #token ~= 32
        or (kind ~= 'submission' and kind ~= 'sync'))) then
    return redis.error_reply('Invalid task energy operation')
end
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local remaining, last = capacity, now
local current = redis.call('GET', KEYS[1])
if current then
    local tokens, stamp = string.match(current, '^(%d+):(%d+)$')
    if not tokens or not stamp then return redis.error_reply('Invalid task energy balance') end
    remaining, last = math.min(capacity, tonumber(tokens)), tonumber(stamp)
    if remaining < capacity and now >= last + interval then
        local restored = math.floor((now - last) / interval)
        remaining, last = math.min(capacity, remaining + restored), last + restored * interval
    end
end
local accepted = 1
local receipt, owner, previousToken, previousAmount, previousKind, state
if op ~= 'status' then
    receipt = redis.call('GET', KEYS[2])
    if receipt then
        owner, previousToken, previousAmount, previousKind, state = string.match(receipt, '^(%x+):(%x+):(%d+):(%a+):(%a+)$')
        if not owner or not previousToken or not previousAmount or not previousKind or not state then
            return redis.error_reply('Invalid task energy receipt')
        end
    end
end
local nextReceipt, receiptTtl, addPending, removePending
if op == 'reserve' then
    if receipt and (owner ~= user or tonumber(previousAmount) ~= amount or previousKind ~= kind) then
        return redis.error_reply('Task energy receipt binding mismatch')
    end
    if state == 'charged' then
        -- Retry of the same operation on this node does not consume another token.
        token = previousToken
    elseif state == 'settled' or (state == 'refunded' and kind == 'sync') then
        accepted = 0
    elseif remaining < amount then
        accepted = 0
    else
        -- A submission retry after a confirmed rollback may reopen a refunded receipt.
        -- The new generation token prevents an old compensation from refunding it.
        if remaining == capacity then last = now end
        remaining = remaining - amount
        nextReceipt = user .. ':' .. token .. ':' .. amount .. ':' .. kind .. ':charged'
        receiptTtl = kind == 'submission' and 691200000 or 86400000
        addPending = kind == 'submission'
    end
elseif op == 'refund' or op == 'settle' then
    if not receipt or owner ~= user or previousToken ~= token or previousKind ~= kind or state ~= 'charged' then
        accepted = 0
    else
        if op == 'refund' then remaining = math.min(capacity, remaining + tonumber(previousAmount)) end
        local final = op == 'refund' and 'refunded' or 'settled'
        nextReceipt = user .. ':' .. token .. ':' .. previousAmount .. ':' .. kind .. ':' .. final
        receiptTtl = 86400000
        removePending = kind == 'submission'
    end
end
local nextRefill, retry = now, 0
if remaining == capacity then
    redis.call('DEL', KEYS[1])
else
    nextRefill = last + interval
    retry = math.max(1, math.ceil((nextRefill - now) / 1000))
    local ttl = math.max(1, last + (capacity - remaining) * interval - now)
    redis.call('SET', KEYS[1], string.format('%d:%.0f', remaining, last), 'PX', ttl)
end
if nextReceipt then redis.call('SET', KEYS[2], nextReceipt, 'PX', receiptTtl) end
if addPending then redis.call('ZADD', KEYS[3], now + 15000, id) end
if removePending then redis.call('ZREM', KEYS[3], id) end
return {accepted, remaining, retry, nextRefill, token}
